// Feeds the watch from a Nocturne server: signs in with a device code the watch shows, then reads
// the summary each time a new reading is due.

var nocturne = require('./nocturne');
var settings = require('./settings');
var summary = require('./summary');
var timers = require('./timers');
var wire = require('./wire');

var Key = wire.Key;
var SignInResult = nocturne.SignInResult;
var UnitsSetting = settings.UnitsSetting;

var SUMMARY_HOURS = 3;
var RETRY_MS = 60 * 1000;
// How often a failed sign-in is tried again while the settings page is open.
var OPEN_PAGE_RETRY_MS = 4 * 1000;
var SLOW_DOWN_MS = 5 * 1000;
var UNITS_KEY = 'nocturne.units';
var UNITS_MAX_AGE_MS = 60 * 60 * 1000;

var Phase = Object.freeze({
  NoServer: 'NoServer',
  SigningIn: 'SigningIn',
  Refused: 'Refused',
  Reading: 'Reading',
  // Saved settings are on their way to `start`, which sends all that a refresh would.
  Restarting: 'Restarting'
});

// What the watch shows when it cannot show a reading, or why a reading is not updating.
var Notice = Object.freeze({
  None: '',
  NoServer: 'Enter your Nocturne server in the watchface settings',
  NoReadings: 'Nocturne has no glucose readings',
  Unreachable: 'Cannot connect to Nocturne',
  SignInRefused: 'Sign-in refused. Save the settings to try again.',
  ServerError: 'Nocturne error '
});

function noticeFor(error) {
  if (error instanceof nocturne.HttpError) {
    return Notice.ServerError + error.status;
  }
  return Notice.Unreachable;
}

// A request to a site the person has not allowed fails as a network error, or on older Pebble apps
// as a 403 the app makes up.
function isRefusedByPhone(error) {
  return !(error instanceof nocturne.HttpError) || error.status === 403;
}

// "https://you.nocturne.run/oauth/device" as the watch shows it: "you.nocturne.run/oauth/device".
function displayUrl(url) {
  return String(url || '').replace(/^https?:\/\//i, '');
}

// A server's text as the settings page may hold it. Clay pastes the page's data into a script tag
// with String.replace, where `<` could end the script and `$` is a pattern.
function pageSafe(text) {
  return String(text || '').replace(/[<>$\s]/g, encodeURIComponent);
}

// The sign-in page to open in a browser, with the code filled in when the server gives such a link.
function signInLink(grant) {
  var url = grant.verificationUriComplete || grant.verificationUri;
  return /^https?:\/\//i.test(url) ? pageSafe(url) : '';
}

// `deps`: { client, outbox, store, schedule, cancel, now }.
function Feeder(deps) {
  this._client = deps.client;
  this._outbox = deps.outbox;
  this._store = deps.store;
  this._schedule = deps.schedule || timers.schedule;
  this._cancel = deps.cancel || timers.cancel;
  this._now = deps.now || function () { return Date.now(); };
  this._timer = null;
  this._generation = 0;
  this._phase = Phase.NoServer;
  this._auth = null;
  // The device sign-in waiting for approval: { server, code, link, address, expiresAt }.
  this._grant = null;
  // Why the last request failed, as a Notice, until one succeeds.
  this._problem = Notice.None;
  this._mayNeedPermission = false;
  // When the last sign-in request failed; null while one is under way.
  this._signInFailedAt = null;
  // The generation whose read is in flight, if any.
  this._polling = null;
}

Feeder.prototype.phase = function () {
  return this._phase;
};

Feeder.prototype._server = function () {
  return nocturne.normalizeServer(settings.read(this._store).serverUrl);
};

Feeder.prototype._send = function (fields) {
  this._outbox.send(fields);
};

Feeder.prototype._notice = function (text) {
  var message = {};
  message[Key.Notice] = text;
  this._send(message);
};

Feeder.prototype._showAuth = function (code, url) {
  var message = {};
  message[Key.AuthCode] = code;
  message[Key.AuthUrl] = url;
  this._auth = message;
  this._send(message);
};

Feeder.prototype._clearAuth = function () {
  if (this._auth) {
    this._showAuth('', '');
    this._auth = null;
  }
};

Feeder.prototype._later = function (generation, ms, step) {
  var self = this;
  this._cancel(this._timer);
  this._timer = this._schedule(function () {
    self._timer = null;
    if (generation === self._generation) {
      step.call(self, generation);
    }
  }, ms);
};

// Starts over from the saved settings: on load, and after they change.
Feeder.prototype.start = function () {
  this._generation++;
  this._cancel(this._timer);
  this._timer = null;
  this._grant = null;
  this._problem = Notice.None;
  var server = this._server();
  if (!server) {
    this._phase = Phase.NoServer;
    this._clearAuth();
    this._notice(Notice.NoServer);
    return;
  }
  if (this._client.isSignedIn(server)) {
    this._poll(this._generation);
  } else {
    this._signIn(this._generation);
  }
};

// The watch asked for data: it has just started, or the phone link came back.
Feeder.prototype.refresh = function () {
  switch (this._phase) {
    case Phase.Reading:
      // A read under way sends anyway; a second one would only double the token refreshes.
      if (this._polling !== this._generation) {
        this._poll(this._generation);
      }
      break;
    case Phase.SigningIn:
      if (this._auth) {
        this._send(this._auth);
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

// Saved settings: sign out if asked, or of a server no longer used, then start over.
Feeder.prototype.settingsSaved = function (previousServer) {
  var self = this;
  var values = settings.read(this._store);
  var server = this._server();
  var signOuts = [];
  var forget = values.signOut || Boolean(previousServer && previousServer !== server);
  if (!forget && this._awaitsApproval(server)) {
    // The person may have this code open in a browser: a new sign-in would replace it.
    return Promise.resolve();
  }
  this._phase = Phase.Restarting;
  if (previousServer && previousServer !== server) {
    signOuts.push(this._client.signOut(previousServer));
  }
  if (forget) {
    // End the old feed first: a read of the old server finishing now, or its reading still
    // waiting to go, would otherwise reach the watch after the Forget.
    this._generation++;
    this._cancel(this._timer);
    this._timer = null;
    var message = {};
    message[Key.Forget] = wire.Source.Nocturne;
    this._outbox.replace(message);
  }
  if (values.signOut) {
    settings.clearSignOut(this._store);
    this._store.remove(UNITS_KEY);
    if (server) {
      signOuts.push(this._client.signOut(server));
    }
  }
  return Promise.all(signOuts).then(function () { self.start(); });
};

Feeder.prototype.server = function () {
  return this._server();
};

Feeder.prototype._awaitsApproval = function (server) {
  return this._phase === Phase.SigningIn && Boolean(this._grant) &&
    this._grant.server === server && this._now() < this._grant.expiresAt;
};

// Signs in to the address in the open settings page, and saves it. A sign-in to that server that
// is done or waits for approval stays as it is.
Feeder.prototype.signIn = function (serverUrl) {
  var previousServer = this._server();
  var server = nocturne.normalizeServer(serverUrl);
  settings.saveServerUrl(this._store, String(serverUrl || '').trim());
  if (server && server === previousServer &&
      (this._phase === Phase.Reading || this._awaitsApproval(server))) {
    return Promise.resolve();
  }
  this._grant = null;
  this._problem = Notice.None;
  this._clearAuth();
  return this.settingsSaved(previousServer);
};

// The open settings page is waiting: try a failed sign-in again soon, since the person may just have
// allowed the connection.
Feeder.prototype.retrySignIn = function () {
  if (this._phase === Phase.SigningIn && this._signInFailedAt !== null &&
      this._now() - this._signInFailedAt >= OPEN_PAGE_RETRY_MS) {
    this._cancel(this._timer);
    this._timer = null;
    this._signIn(this._generation);
  }
};

// The sign-in as the settings page shows it. Never holds a token or the device code.
Feeder.prototype.signInStatus = function () {
  var grant = this._phase === Phase.SigningIn ? this._grant : null;
  var phase = this._phase;
  if (phase === Phase.Restarting) {
    // The page asks again only while a sign-in is under way.
    phase = this._server() ? Phase.SigningIn : Phase.NoServer;
  }
  return {
    phase: phase,
    server: pageSafe(displayUrl(this._server())),
    code: grant ? grant.code : '',
    link: grant ? grant.link : '',
    address: grant ? grant.address : '',
    problem: this._problem,
    mayNeedPermission: this._problem !== Notice.None && this._mayNeedPermission
  };
};

Feeder.prototype._signIn = function (generation) {
  var self = this;
  var server = this._server();
  this._phase = Phase.SigningIn;
  this._grant = null;
  this._signInFailedAt = null;
  this._client.beginSignIn(server).then(function (grant) {
    if (generation !== self._generation) return;
    var expiresAt = self._now() + (grant.expiresIn || 0) * 1000;
    self._problem = Notice.None;
    self._grant = {
      server: server,
      code: pageSafe(grant.userCode),
      link: signInLink(grant),
      address: pageSafe(displayUrl(grant.verificationUri)),
      expiresAt: expiresAt
    };
    self._showAuth(grant.userCode, displayUrl(grant.verificationUri));
    self._notice(Notice.None);
    self._later(generation, grant.interval * 1000, function (g) {
      self._awaitApproval(g, grant, grant.interval * 1000, expiresAt);
    });
  }, function (error) {
    if (generation !== self._generation) return;
    self._problem = noticeFor(error);
    self._mayNeedPermission = isRefusedByPhone(error);
    self._signInFailedAt = self._now();
    self._notice(self._problem);
    self._later(generation, RETRY_MS, self._signIn);
  });
};

Feeder.prototype._awaitApproval = function (generation, grant, interval, expiresAt) {
  var self = this;
  var server = this._server();

  function again(ms) {
    if (self._now() >= expiresAt) {
      self._signIn(generation);
      return;
    }
    self._later(generation, ms, function (g) {
      self._awaitApproval(g, grant, ms, expiresAt);
    });
  }

  this._client.completeSignIn(server, grant.deviceCode).then(function (result) {
    if (generation !== self._generation) return;
    switch (result) {
      case SignInResult.Complete:
        self._clearAuth();
        self._poll(generation);
        break;
      case SignInResult.Pending:
        again(interval);
        break;
      case SignInResult.SlowDown:
        again(interval + SLOW_DOWN_MS);
        break;
      case SignInResult.Expired:
        self._signIn(generation);
        break;
      case SignInResult.Denied:
        self._phase = Phase.Refused;
        self._clearAuth();
        self._notice(Notice.SignInRefused);
        break;
    }
  }, function () {
    if (generation !== self._generation) return;
    again(interval);
  });
};

// The unit to show glucose in: the setting, or the server's own, read at most hourly.
Feeder.prototype._unit = function (server) {
  var setting = settings.read(this._store).units;
  if (setting !== UnitsSetting.Server) {
    return Promise.resolve(setting);
  }
  var self = this;
  var cached = this._store.get(UNITS_KEY);
  var fresh = cached && cached.server === server && this._now() - cached.at < UNITS_MAX_AGE_MS;
  if (fresh) {
    return Promise.resolve(cached.unit);
  }
  return this._client.units(server).then(function (unit) {
    self._store.set(UNITS_KEY, { server: server, unit: unit, at: self._now() });
    return unit;
  }, function (error) {
    if (cached && cached.server === server) {
      return cached.unit;
    }
    throw error;
  });
};

Feeder.prototype._poll = function (generation) {
  var self = this;
  var server = this._server();
  this._phase = Phase.Reading;
  this._cancel(this._timer);
  this._timer = null;
  this._polling = generation;

  function settled() {
    if (self._polling === generation) {
      self._polling = null;
    }
  }

  Promise.all([this._client.summary(server, SUMMARY_HOURS), this._unit(server)]).then(function (results) {
    settled();
    if (generation !== self._generation) return;
    self._problem = Notice.None;
    var message = summary.toWatchMessage(results[0], results[1]) || {};
    message[Key.Notice] = message[Key.ReadingTime] ? Notice.None : Notice.NoReadings;
    // Signed in: repeat the clear of the sign-in code, in case the one that ended it was dropped.
    message[Key.AuthCode] = '';
    self._send(message);
    self._later(generation, summary.nextPollDelay(results[0], self._now()), self._poll);
  }, function (error) {
    settled();
    if (generation !== self._generation) return;
    if (error instanceof nocturne.SignedOutError) {
      self._signIn(generation);
      return;
    }
    self._problem = noticeFor(error);
    self._notice(self._problem);
    self._later(generation, RETRY_MS, self._poll);
  });
};

module.exports = {
  Feeder: Feeder,
  Phase: Phase,
  Notice: Notice,
  displayUrl: displayUrl
};
