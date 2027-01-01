// Feeds the watch from the Nocturne server in the settings: signs in first when that is needed
// (sign-in.js), then reads (reading.js). This module only says which of the two runs, and what the
// watch and the settings page hear of it.

var alerts = require('./alerts');
var health = require('./health');
var nocturne = require('./nocturne');
var notices = require('./notices');
var PluginSource = require('../plugin/source');
var Reading = require('./reading');
var settings = require('./settings');
var signIn = require('./sign-in');
var summary = require('./summary');
var timers = require('./timers');
var units = require('./units');
var wire = require('./wire');

var Key = wire.Key;
var Notice = notices.Notice;

// A message that says nothing new is sent again after this long, for the watch to know that the
// alerts are still read. Well within alerts.js `KNOWN_FOR_SECONDS`.
var REPEAT_MS = 4 * 60 * 1000;

var Phase = Object.freeze({
  NoServer: 'NoServer',
  SigningIn: 'SigningIn',
  Refused: 'Refused',
  Reading: 'Reading',
  // Saved settings are on their way to `start`, which sends all that a refresh would.
  Restarting: 'Restarting'
});

// A request to a site the person has not allowed fails as a network error, or on older Pebble apps
// as a 403 the app makes up.
function isRefusedByPhone(error) {
  return !(error instanceof nocturne.HttpError) || error.status === 403;
}

// `deps`: { client, outbox, store, watch, schedule, cancel, now }.
function Feeder(deps) {
  var self = this;
  this._client = deps.client;
  this._outbox = deps.outbox;
  this._store = deps.store;
  this._now = deps.now || function () { return Date.now(); };
  this._phase = Phase.NoServer;
  // The sign-in code on the watch, as the message that showed it.
  this._auth = null;
  // Why the last request failed, as a Notice, until one succeeds.
  this._problem = Notice.None;
  this._mayNeedPermission = false;
  // The last summary message, as { text, at }, unless the watch may not have it.
  this._shown = null;
  this._outbox.onDropped = function () { self._shown = null; };

  function shared(reports) {
    reports.client = deps.client;
    reports.store = deps.store;
    reports.schedule = deps.schedule || timers.schedule;
    reports.cancel = deps.cancel || timers.cancel;
    reports.now = function () { return self._now(); };
    reports.onFailure = reports.onFailure || function (error) { self._failed(error); };
    return reports;
  }

  this._signIn = new signIn.SignIn(shared({
    onCode: function (code, address) {
      self._problem = Notice.None;
      self._showAuth(code, address);
      self._notice(Notice.None);
    },
    onDone: function () {
      self._clearAuth();
      self._read();
    },
    onRefused: function () {
      self._phase = Phase.Refused;
      self._clearAuth();
      self._notice(Notice.SignInRefused);
    }
  }));

  // The signed-in person turned on a feature that needs more scopes. The reading goes on meanwhile,
  // and only the settings page shows the code.
  this._allowing = new signIn.SignIn(shared({
    once: true,
    isApproved: function (server, features) { return self._client.isGranted(server, features); },
    onCode: function () {},
    onDone: function () { self._reading.now(); },
    onRefused: function () { self._allowRefused = true; },
    onFailure: function (error) { self._allowFailure = error; }
  }));
  this._allowRefused = false;
  this._allowFailure = null;

  this._health = new health.Health(shared({ outbox: deps.outbox, watch: deps.watch }));

  this._reading = new Reading(shared({
    onSummary: function (answer, unit) {
      self._showSummary(answer, unit);
      self._health.round(self.server());
    },
    onSignedOut: function () { self._beginSignIn(); }
  }));
}

Feeder.prototype.phase = function () {
  return this._phase;
};

Feeder.prototype.server = function () {
  return nocturne.normalizeServer(settings.read(this._store).serverUrl);
};

Feeder.prototype._notice = function (text) {
  this._shown = null;
  var message = {};
  message[Key.Notice] = text;
  this._outbox.send(message);
};

Feeder.prototype._failed = function (error) {
  this._problem = notices.noticeFor(error);
  this._mayNeedPermission = isRefusedByPhone(error);
  this._notice(this._problem);
};

Feeder.prototype._showAuth = function (code, address) {
  this._shown = null;
  var message = {};
  message[Key.AuthCode] = code;
  message[Key.AuthUrl] = address;
  this._auth = message;
  this._outbox.send(message);
};

Feeder.prototype._clearAuth = function () {
  if (this._auth) {
    this._showAuth('', '');
    this._auth = null;
  }
};

Feeder.prototype._showSummary = function (answer, unit) {
  this._problem = Notice.None;
  var message = summary.toWatchMessage(answer, unit) || {};
  message[Key.Notice] = message[Key.ReadingTime] ? Notice.None : Notice.NoReadings;
  // Signed in: repeat the clear of the sign-in code, in case the one that ended it was dropped.
  message[Key.AuthCode] = '';
  var fields = alerts.toFields(answer, this._wantsAlerts(),
    this._client.allows(this.server(), nocturne.Feature.Alerts));
  Object.keys(fields).forEach(function (key) { message[key] = fields[key]; });
  this._sendUnlessShown(message);
};

Feeder.prototype._wantsAlerts = function () {
  return settings.features(this._store).indexOf(nocturne.Feature.Alerts) >= 0;
};

// Sent apart from an answer, for the watch to hear it also when the server gives none.
Feeder.prototype._expectAlerts = function (isDue) {
  this._outbox.send(alerts.toFieldsBefore(Boolean(this.server()) && this._wantsAlerts(), isDue));
};

Feeder.prototype._sendUnlessShown = function (message) {
  var text = JSON.stringify(message);
  var shown = this._shown;
  if (shown && shown.text === text && this._now() - shown.at < REPEAT_MS) {
    return;
  }
  this._shown = { text: text, at: this._now() };
  this._outbox.send(message);
};

Feeder.prototype._read = function () {
  this._phase = Phase.Reading;
  this._reading.start(this.server());
};

Feeder.prototype._beginSignIn = function (features) {
  this._phase = Phase.SigningIn;
  this._stopAllowing();
  this._signIn.start(this.server(), features || settings.features(this._store));
};

Feeder.prototype._stopAllowing = function () {
  this._allowing.stop();
  this._allowRefused = false;
  this._allowFailure = null;
};

Feeder.prototype._stop = function () {
  this._shown = null;
  this._signIn.stop();
  this._stopAllowing();
  this._reading.stop();
  this._health.stop();
};

// Starts over from the saved settings: on load, and after they change.
Feeder.prototype.start = function (features) {
  this._stop();
  this._problem = Notice.None;
  var server = this.server();
  this._expectAlerts(true);
  if (!server) {
    this._phase = Phase.NoServer;
    this._clearAuth();
    this._notice(Notice.NoServer);
  } else if (this._client.isSignedIn(server)) {
    this._read();
  } else {
    this._beginSignIn(features);
  }
};

// The watch asked for data: it has just started, or the phone link came back.
Feeder.prototype.refresh = function () {
  this._shown = null;
  // A link that keeps coming back must not hide that no alert can come.
  this._expectAlerts(this._phase === Phase.Reading && this._problem === Notice.None);
  switch (this._phase) {
    case Phase.Reading:
      this._reading.now();
      break;
    case Phase.SigningIn:
      if (this._auth) {
        this._outbox.send(this._auth);
      }
      break;
    case Phase.NoServer:
      this._notice(Notice.NoServer);
      break;
    case Phase.Refused:
      this._notice(Notice.SignInRefused);
      break;
  }
};

// A message from the watch.
Feeder.prototype.received = function (payload) {
  if (payload[Key.Refresh] !== undefined || payload.Refresh !== undefined) {
    this.refresh();
  }
  if (this._phase === Phase.Reading) {
    this._health.received(payload);
  }
};

// Saved settings: sign out if asked, or of a server no longer used, then start over.
Feeder.prototype.settingsSaved = function (previousServer, features) {
  var self = this;
  var server = this.server();
  var signOut = settings.read(this._store).signOut;
  var moved = Boolean(previousServer && previousServer !== server);
  var signOuts = [];
  if (!signOut && !moved && this._phase === Phase.SigningIn && this._signIn.awaitsApproval(server)) {
    // A new sign-in would replace the code that the person is looking at.
    this._expectAlerts(false);
    return Promise.resolve();
  }
  this._phase = Phase.Restarting;
  // End the old feed first: a read of the old server finishing now, or its reading still waiting
  // to go, would otherwise reach the watch after the Forget.
  this._stop();
  if (moved || signOut) {
    settings.stopSendingHealth(this._store);
    PluginSource.forget(this._store);
    this._health.forget();
    var message = {};
    message[Key.Forget] = wire.Source.Nocturne;
    this._outbox.replace(message);
  }
  if (moved) {
    signOuts.push(this._client.signOut(previousServer));
  }
  if (signOut) {
    settings.clearSignOut(this._store);
    units.forget(this._store);
    if (server) {
      signOuts.push(this._client.signOut(server));
    }
  }
  return Promise.all(signOuts).then(function () { self.start(features); });
};

// Signs in to the address in the open settings page, and saves it. A sign-in to that server that
// waits for approval stays as it is, and so does one that is done, unless the person has still to
// allow one of `features`, the ones turned on in the page.
Feeder.prototype.signIn = function (serverUrl, features) {
  var previousServer = this.server();
  var server = nocturne.normalizeServer(serverUrl);
  settings.saveServerUrl(this._store, String(serverUrl || '').trim());
  if (server && server === previousServer) {
    if (this._phase === Phase.Reading) {
      this._allow(server, features || []);
      return Promise.resolve();
    }
    if (this._phase === Phase.SigningIn && this._signIn.awaitsApproval(server)) {
      return Promise.resolve();
    }
  }
  this._signIn.stop();
  this._problem = Notice.None;
  this._clearAuth();
  return this.settingsSaved(previousServer, features);
};

Feeder.prototype._allow = function (server, features) {
  var self = this;
  var missing = features.some(function (feature) { return !self._client.allows(server, feature); });
  if (missing && !this._allowing.awaitsApproval(server)) {
    this._stopAllowing();
    this._allowing.start(server, features);
  }
};

// The open settings page is waiting for a sign-in.
Feeder.prototype.retrySignIn = function () {
  if (this._phase === Phase.SigningIn) {
    this._signIn.hurry();
  }
};

// The sign-in as the settings page shows it. Never holds a token or the device code.
Feeder.prototype.signInStatus = function () {
  var phase = this._phase;
  if (phase === Phase.Restarting) {
    // The page asks again only while a sign-in is under way.
    phase = this.server() ? Phase.SigningIn : Phase.NoServer;
  }
  var self = this;
  var server = this.server();
  var allowing = phase === Phase.Reading;
  var waiting = (allowing ? this._allowing : this._signIn).waiting();
  var failure = allowing && this._allowFailure;
  var problem = failure ? notices.noticeFor(failure) : this._problem;
  return {
    phase: phase,
    server: signIn.pageSafe(signIn.displayUrl(server)),
    code: waiting.code,
    link: waiting.link,
    address: waiting.address,
    problem: problem,
    mayNeedPermission: problem !== Notice.None &&
      (failure ? isRefusedByPhone(failure) : this._mayNeedPermission),
    // The features the person has allowed, and how the request for more stands.
    allowed: Object.keys(nocturne.Feature).filter(function (feature) {
      return self._client.allows(server, feature);
    }),
    allowing: allowing && this._allowing.isUnderWay(),
    allowRefused: allowing && this._allowRefused,
    health: this._health.status(server)
  };
};

module.exports = {
  Feeder: Feeder,
  Phase: Phase,
  Notice: Notice,
  displayUrl: signIn.displayUrl
};
