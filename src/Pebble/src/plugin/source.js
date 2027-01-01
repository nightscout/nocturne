// Answers a watchface that reads Nocturne's values.
//
// The Pebble app hands `validUntilMs` on and removes nothing itself, and after an error a watchface
// keeps what it has. So a read that fails is no error here: while the last answer of the server still
// holds it is given again, and after that the answer comes without the values, which clears them.

var nocturne = require('../pkjs/nocturne');
var settings = require('../pkjs/settings');
var units = require('../pkjs/units');
var values = require('../pkjs/values');

var CACHE_KEY = 'nocturne.plugin';
var SUMMARY_HOURS = 3;
// More than one watchface, or a page that lists plugins, can ask at the same time: one answer does for all.
var SHARE_MS = 30 * 1000;
// How long an answer without an end is good for.
var NO_END_MS = 5 * 60 * 1000;
var INSTANCE = 'current';

// `deps`: { client, store, now }.
function Source(deps) {
  this._deps = deps;
}

// The server whose values the person shares, or '' when there is none. The permission of the Pebble app is
// not enough: its assistant reads every plugin without one.
Source.prototype._server = function () {
  var saved = settings.read(this._deps.store);
  var server = nocturne.normalizeServer(saved.serverUrl);
  return saved.shareValues && this._deps.client.isSignedIn(server) ? server : '';
};

// The summary and unit to show: { server, at, ahead, unit, summary }, `ahead` being how far the
// server's clock is ahead of the phone's. Null when the person
// is not signed in, or shares nothing.
Source.prototype._latest = function () {
  var self = this;
  var deps = this._deps;
  var server = this._server();
  if (!server) {
    deps.store.remove(CACHE_KEY);
    return Promise.resolve(null);
  }
  var cached = deps.store.get(CACHE_KEY);
  if (cached && cached.server !== server) {
    cached = null;
  }
  if (cached && Math.abs(deps.now() - cached.at) < SHARE_MS) {
    return Promise.resolve(cached);
  }
  return Promise.all([deps.client.summary(server, SUMMARY_HOURS), units.read(deps, server)]).then(function (results) {
    if (self._server() !== server) {
      // The person signed out, or stopped sharing, while the answer was on its way.
      return null;
    }
    var at = deps.now();
    var answer = {
      server: server, at: at, unit: results[1], summary: results[0],
      ahead: results[0] && results[0].serverMills ? results[0].serverMills - at : 0
    };
    deps.store.set(CACHE_KEY, answer);
    return answer;
  }, function (error) {
    if (error instanceof nocturne.SignedOutError) {
      deps.store.remove(CACHE_KEY);
      return null;
    }
    return self._server() === server ? cached : null;
  });
};

// `names`: the properties that the watchface asked for, or nothing for all. One that it did not ask for
// must not end its update early.
Source.prototype.answer = function (names) {
  var deps = this._deps;
  return this._latest().then(function (latest) {
    var now = deps.now();
    var ahead = latest ? latest.ahead : 0;
    var current = latest ? values.read(latest.summary, latest.unit, now + ahead, names) : { properties: {}, holdsUntil: null };
    var properties = { name: { shortText: { text: 'Glucose' }, longText: { text: 'Nocturne' } } };
    Object.keys(current.properties).forEach(function (name) { properties[name] = current.properties[name]; });
    return {
      validUntilMs: current.holdsUntil === null ? now + NO_END_MS : current.holdsUntil - ahead,
      instances: [{ instanceId: INSTANCE, properties: properties }]
    };
  });
};

// A sign-out or another server: the values are another person's now.
Source.forget = function (store) {
  store.remove(CACHE_KEY);
};

module.exports = Source;
