// One device sign-in: asks the server for a code, shows it, and waits for the person's answer.
// An expired code is replaced and a failed request is tried again, until `stop`. With `once`, both end
// it: the person is signed in already, and asks again on the settings page if they still want to.

var nocturne = require('./nocturne');
var timers = require('./timers');

var SignInResult = nocturne.SignInResult;

var RETRY_MS = 60 * 1000;
// How soon a failed request may be tried again while the settings page is open.
var OPEN_PAGE_RETRY_MS = 4 * 1000;
var SLOW_DOWN_MS = 5 * 1000;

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

// `deps`: { client, schedule, cancel, now, once } and what it reports: `onCode(code, address)` for the
// watch, `onFailure(error)`, `onDone()` and `onRefused()`. `isApproved(server)` is for a
// person who is signed in: see `_askGrant`.
function SignIn(deps) {
  this._deps = deps;
  this._run = new timers.Run(deps);
  this._server = '';
  this._features = [];
  // What waits for approval: { code, link, address, expiresAt }.
  this._waiting = null;
  // When the last request failed; null while one is under way.
  this._failedAt = null;
}

SignIn.prototype.stop = function () {
  this._run.stop();
  this._underWay = false;
  this._waiting = null;
  this._failedAt = null;
};

// Asks for the scopes of `features` (nocturne.js `Feature`) besides those of the face.
SignIn.prototype.start = function (server, features) {
  var self = this;
  this.stop();
  this._server = server;
  this._features = features;
  this._underWay = true;
  this._deps.client.beginSignIn(server, features).then(this._run.only(function (grant) {
    var expiresAt = self._deps.now() + (grant.expiresIn || 0) * 1000;
    self._waiting = {
      code: pageSafe(grant.userCode),
      link: signInLink(grant),
      address: pageSafe(displayUrl(grant.verificationUri)),
      expiresAt: expiresAt
    };
    self._deps.onCode(grant.userCode, displayUrl(grant.verificationUri));
    self._askLater(grant.deviceCode, grant.interval * 1000, expiresAt);
  }), this._run.only(function (error) {
    self._failedAt = self._deps.now();
    self._deps.onFailure(error);
    if (self._deps.once) {
      self.stop();
    } else {
      self._run.later(RETRY_MS, function () { self._again(); });
    }
  }));
};

SignIn.prototype._again = function () {
  this.start(this._server, this._features);
};

SignIn.prototype._expired = function () {
  if (this._deps.once) {
    this.stop();
  } else {
    this._again();
  }
};

SignIn.prototype._askLater = function (deviceCode, interval, expiresAt) {
  var self = this;
  this._run.later(interval, function () { self._ask(deviceCode, interval, expiresAt); });
};

SignIn.prototype._ask = function (deviceCode, interval, expiresAt) {
  var self = this;

  function again(ms) {
    if (self._deps.now() >= expiresAt) {
      self._expired();
    } else {
      self._askLater(deviceCode, ms, expiresAt);
    }
  }

  this._deps.client.completeSignIn(this._server, deviceCode).then(this._run.only(function (result) {
    switch (result) {
      case SignInResult.Complete:
        self.stop();
        self._deps.onDone();
        break;
      case SignInResult.Pending:
        again(interval);
        break;
      case SignInResult.SlowDown:
        again(interval + SLOW_DOWN_MS);
        break;
      case SignInResult.Expired:
        self._expired();
        break;
      case SignInResult.Denied:
        self.stop();
        self._deps.onRefused();
        break;
    }
  }), this._run.only(function () {
    if (self._deps.isApproved) {
      self._askGrant(function () { again(interval); });
    } else {
      again(interval);
    }
  }));
};

// An answer that got lost may have been the tokens. The server revokes the whole grant when a used
// code comes again, and with it the sign-in that the person has. So ask about the grant instead,
// until the server answers, and use the code again only when it is not approved yet.
SignIn.prototype._askGrant = function (notApproved) {
  var self = this;
  this._deps.isApproved(this._server, this._features).then(this._run.only(function (approved) {
    if (approved) {
      self.stop();
      self._deps.onDone();
    } else {
      notApproved();
    }
  }), this._run.only(function () {
    self._run.later(RETRY_MS, function () { self._askGrant(notApproved); });
  }));
};

// The person may have a code for this server open in a browser.
SignIn.prototype.awaitsApproval = function (server) {
  return Boolean(this._waiting) && this._server === server &&
    this._deps.now() < this._waiting.expiresAt;
};

// The settings page is open: a failed request need not wait out the minute, since the person may
// just have allowed the connection.
SignIn.prototype.hurry = function () {
  if (this._failedAt !== null && this._deps.now() - this._failedAt >= OPEN_PAGE_RETRY_MS) {
    this._again();
  }
};

SignIn.prototype.isUnderWay = function () {
  return this._underWay;
};

// What the settings page shows: { code, link, address }. Never the device code.
SignIn.prototype.waiting = function () {
  return this._waiting || { code: '', link: '', address: '' };
};

module.exports = { SignIn: SignIn, displayUrl: displayUrl, pageSafe: pageSafe };
