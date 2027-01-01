// A Nocturne server, signed in to with the OAuth device flow (RFC 8628): the watch shows a code, and
// the person enters it on the server's /oauth/device page while signed in. The client registers
// itself (RFC 7591) as the known `dev.nocturne.pebble` app, so the consent page names it.

var models = require('./models');

// KnownOAuthClients.cs names this software id, so the consent page shows this app by name.
var SOFTWARE_ID = 'dev.nocturne.pebble';
var CLIENT_NAME = 'Nocturne for Pebble';
// What the face needs: Scope.GlucoseRead and Scope.TreatmentsRead.
var SCOPES = 'glucose.read treatments.read';
// What a part that the person turns on needs besides, by the names of Scope.cs.
var Feature = Object.freeze({ Health: 'Health', Alerts: 'Alerts' });
var FEATURE_SCOPES = Object.freeze({
  Health: ['stepcount.readwrite', 'heartrate.readwrite'],
  Alerts: ['alerts.read']
});
var SESSION_KEY = 'nocturne.session';

var GrantType = Object.freeze({
  DeviceCode: 'urn:ietf:params:oauth:grant-type:device_code',
  RefreshToken: 'refresh_token'
});

// The `error` codes of RFC 6749 and RFC 8628 this client acts on.
var OAuthError = Object.freeze({
  AuthorizationPending: 'authorization_pending',
  SlowDown: 'slow_down',
  AccessDenied: 'access_denied',
  ExpiredToken: 'expired_token',
  InvalidClient: 'invalid_client'
});

// One poll of a device sign-in.
var SignInResult = Object.freeze({
  Complete: 'Complete',
  Pending: 'Pending',
  SlowDown: 'SlowDown',
  Denied: 'Denied',
  Expired: 'Expired'
});
// Refresh an access token this long before it expires.
var REFRESH_MARGIN_MS = 60 * 1000;

function SignedOutError(message) {
  this.name = 'SignedOutError';
  this.message = message;
}
SignedOutError.prototype = Object.create(Error.prototype);

function HttpError(status, body) {
  this.name = 'HttpError';
  this.status = status;
  this.message = 'HTTP ' + status + (body && body.error ? ' ' + body.error : '');
  this.error = body && body.error;
}
HttpError.prototype = Object.create(Error.prototype);

// "you.nocturne.run" or "https://you.nocturne.run/" to "https://you.nocturne.run"; '' when empty.
function normalizeServer(input) {
  var server = String(input || '').trim();
  if (!server) {
    return '';
  }
  if (!/^https?:\/\//i.test(server)) {
    server = 'https://' + server;
  }
  return server.replace(/\/+$/, '');
}

function scopesFor(features) {
  return features.reduce(function (scopes, feature) {
    return scopes.concat(FEATURE_SCOPES[feature]);
  }, [SCOPES]).join(' ');
}

// `request` is http.request; `store` holds JSON values ({ get, set, remove }).
function NocturneClient(request, store, now) {
  this._request = request;
  this._store = store;
  this._now = now || function () { return Date.now(); };
}

NocturneClient.prototype._session = function (server) {
  var session = this._store.get(SESSION_KEY);
  return session && session.server === server ? session : { server: server };
};

NocturneClient.prototype._save = function (session) {
  this._store.set(SESSION_KEY, session);
};

NocturneClient.prototype.isSignedIn = function (server) {
  return !!this._session(server).refreshToken || !!this._session(server).accessToken;
};

// Whether the person allowed what `feature` needs. A session from before the features has no scopes.
NocturneClient.prototype.allows = function (server, feature) {
  var session = this._session(server);
  var granted = String((session.accessToken && session.scope) || '').split(' ');
  return FEATURE_SCOPES[feature].every(function (scope) { return granted.indexOf(scope) >= 0; });
};

// Whether the grant has what `features` need, as the server says now: a refresh answers with the
// scopes of the grant.
NocturneClient.prototype.isGranted = function (server, features) {
  var self = this;
  return this._refresh(server).then(function () {
    return features.every(function (feature) { return self.allows(server, feature); });
  });
};

// Forgets the tokens and tells the server to revoke the grant. The client registration is kept.
NocturneClient.prototype.signOut = function (server) {
  var session = this._session(server);
  var token = session.refreshToken || session.accessToken;
  this._save({ server: server, clientId: session.clientId });
  if (!token) {
    return Promise.resolve();
  }
  return this._request({
    method: 'POST',
    url: server + '/api/oauth/revoke',
    form: { token: token }
  }).then(function () {}, function () {});
};

NocturneClient.prototype._register = function (server) {
  var self = this;
  return this._request({
    method: 'POST',
    url: server + '/api/oauth/register',
    json: {
      client_name: CLIENT_NAME,
      software_id: SOFTWARE_ID,
      scope: scopesFor(Object.keys(Feature)),
      redirect_uris: []
    }
  }).then(function (response) {
    if (response.status !== 200 || !response.json || !response.json.client_id) {
      throw new HttpError(response.status, response.json);
    }
    var session = self._session(server);
    session.clientId = response.json.client_id;
    self._save(session);
    return session.clientId;
  });
};

NocturneClient.prototype._clientId = function (server) {
  var clientId = this._session(server).clientId;
  return clientId ? Promise.resolve(clientId) : this._register(server);
};

// Starts a device sign-in that asks for `features` too. The tokens of a sign-in to this server stay
// in use until the person approves: the server then adds the new scopes to the same grant.
// Resolves with { deviceCode, userCode, verificationUri,
// verificationUriComplete (optional), interval, expiresIn }.
NocturneClient.prototype.beginSignIn = function (server, features, isRetry) {
  var self = this;
  return this._clientId(server).then(function (clientId) {
    return self._request({
      method: 'POST',
      url: server + '/api/oauth/device',
      form: { client_id: clientId, scope: scopesFor(features || []) }
    });
  }).then(function (response) {
    var body = response.json || {};
    if (response.status === 400 && body.error === OAuthError.InvalidClient && !isRetry) {
      // The server no longer knows this registration: register again.
      var session = self._session(server);
      delete session.clientId;
      self._save(session);
      return self.beginSignIn(server, features, true);
    }
    if (response.status !== 200 || !body.device_code) {
      throw new HttpError(response.status, body);
    }
    return {
      deviceCode: body.device_code,
      userCode: body.user_code,
      verificationUri: body.verification_uri,
      verificationUriComplete: body.verification_uri_complete,
      interval: body.interval || 5,
      expiresIn: body.expires_in
    };
  });
};

// One poll of a device sign-in, as a SignInResult.
NocturneClient.prototype.completeSignIn = function (server, deviceCode) {
  var self = this;
  var session = this._session(server);
  return this._request({
    method: 'POST',
    url: server + '/api/oauth/token',
    form: { grant_type: GrantType.DeviceCode, device_code: deviceCode, client_id: session.clientId }
  }).then(function (response) {
    var body = response.json || {};
    if (response.status === 200 && body.access_token) {
      self._saveTokens(server, body);
      return SignInResult.Complete;
    }
    switch (body.error) {
      case OAuthError.AuthorizationPending: return SignInResult.Pending;
      case OAuthError.SlowDown: return SignInResult.SlowDown;
      case OAuthError.AccessDenied: return SignInResult.Denied;
      case OAuthError.ExpiredToken: return SignInResult.Expired;
      default: throw new HttpError(response.status, body);
    }
  });
};

NocturneClient.prototype._saveTokens = function (server, body) {
  var session = this._session(server);
  session.accessToken = body.access_token;
  session.refreshToken = body.refresh_token || session.refreshToken;
  session.expiresAt = this._now() + (body.expires_in || 0) * 1000;
  // RFC 6749: a server that leaves it out granted what was asked, or what the last token had.
  session.scope = body.scope || session.scope;
  this._save(session);
};

// One refresh per server at a time. The server rotates the refresh token on each use and revokes
// the whole grant when an old one comes back after its short grace window, so requests that find
// the access token expired together must share one refresh.
NocturneClient.prototype._refresh = function (server) {
  var self = this;
  this._refreshing = this._refreshing || {};
  if (!this._refreshing[server]) {
    this._refreshing[server] = this._rotate(server).then(function (token) {
      delete self._refreshing[server];
      return token;
    }, function (error) {
      delete self._refreshing[server];
      throw error;
    });
  }
  return this._refreshing[server];
};

NocturneClient.prototype._rotate = function (server) {
  var self = this;
  var session = this._session(server);
  if (!session.refreshToken) {
    return Promise.reject(new SignedOutError('no refresh token'));
  }
  return this._request({
    method: 'POST',
    url: server + '/api/oauth/token',
    form: { grant_type: GrantType.RefreshToken, refresh_token: session.refreshToken, client_id: session.clientId }
  }).then(function (response) {
    var body = response.json || {};
    if (response.status === 200 && body.access_token) {
      self._saveTokens(server, body);
      return body.access_token;
    }
    if (response.status === 400 || response.status === 401) {
      // The watchface and the plugin share the session. The other one has used this token already, and
      // stored what came for it.
      var stored = self._session(server);
      if (stored.accessToken && stored.refreshToken !== session.refreshToken) {
        return stored.accessToken;
      }
      // The grant was revoked or the refresh token expired: the person has to sign in again.
      self._save({ server: server, clientId: session.clientId });
      throw new SignedOutError(body.error || 'refresh refused');
    }
    throw new HttpError(response.status, body);
  });
};

// The access token to use, refreshed when it is about to expire or is the one the server just
// refused. A token another request has already replaced is used as it is.
NocturneClient.prototype._accessToken = function (server, refused) {
  var session = this._session(server);
  if (session.accessToken && session.accessToken !== refused &&
      session.expiresAt - REFRESH_MARGIN_MS > this._now()) {
    return Promise.resolve(session.accessToken);
  }
  return this._refresh(server);
};

NocturneClient.prototype._get = function (server, path) {
  return this._send(server, { url: server + path });
};

NocturneClient.prototype._post = function (server, path, json) {
  return this._send(server, { method: 'POST', url: server + path, json: json });
};

// Sends with the person's token. The refused one of a 401 is refreshed once.
NocturneClient.prototype._send = function (server, options) {
  var self = this;
  function attempt(refused) {
    return self._accessToken(server, refused).then(function (token) {
      return self._request({
        method: options.method,
        url: options.url,
        json: options.json,
        headers: { Authorization: 'Bearer ' + token }
      }).then(function (response) {
        return { token: token, response: response };
      });
    });
  }
  return attempt(null).then(function (first) {
    return first.response.status === 401 ? attempt(first.token) : first;
  }).then(function (result) {
    var response = result.response;
    if (response.status === 401) {
      throw new SignedOutError('unauthorized');
    }
    if (response.status !== 200) {
      throw new HttpError(response.status, response.json);
    }
    return response.json;
  });
};

NocturneClient.prototype.summary = function (server, hours) {
  return this._get(server, '/api/v4/summary?hours=' + hours);
};

// Stores the records of health.js `toRecords`. The server updates one it has already.
NocturneClient.prototype.uploadHealth = function (server, records) {
  var self = this;
  function post(path, list) {
    return list.length ? self._post(server, path, list) : Promise.resolve();
  }
  return post('/api/v4/stepcount', records.steps).then(function () {
    return post('/api/v4/heartrate', records.heartRates);
  });
};

// The tenant's display units, as a GlucoseUnit. The server always names them, so an answer without
// them is not the server's own (a captive portal's page), and a guess would show the wrong number.
NocturneClient.prototype.units = function (server) {
  return this._get(server, '/api/v1/status').then(function (status) {
    var unit = models.parseGlucoseUnit(status && status.settings && status.settings.units);
    if (!unit) {
      throw new Error('no units in the status');
    }
    return unit;
  });
};

module.exports = {
  NocturneClient: NocturneClient,
  SignedOutError: SignedOutError,
  HttpError: HttpError,
  normalizeServer: normalizeServer,
  SignInResult: SignInResult,
  Feature: Feature,
  OAuthError: OAuthError,
  SOFTWARE_ID: SOFTWARE_ID,
  SCOPES: SCOPES
};
