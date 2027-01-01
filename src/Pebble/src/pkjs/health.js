// Uploads the steps and the heart rate of each minute that the watch recorded, while the person has
// that turned on.
//
// The phone holds the only position, one for each watch, and moves it after the server has taken the minutes. So a lost
// message, a closed watchface or a server that is away leaves a gap that the next round fills from
// the watch's own history. Each minute has one identifier, and the server keeps one record for it:
// minutes sent again, also after a reinstall, replace themselves.

var nocturne = require('./nocturne');
var notices = require('./notices');
var settings = require('./settings');
var timers = require('./timers');
var wire = require('./wire');

var Key = wire.Key;
var HealthAccess = wire.HealthAccess;
var Feature = nocturne.Feature;

var STATE_KEY = 'nocturne.health';
var MINUTE = 60;
// The watch keeps about a week of minutes.
var HISTORY_SECONDS = 7 * 24 * 60 * MINUTE;
// The watch reads its whole minute file for each answer, so it is not asked at each glucose reading.
var ROUND_MS = 15 * 60 * 1000;
// A round ends here rather than asking for the last few minutes.
var NEARLY_NOW_SECONDS = 5 * MINUTE;
var ANSWER_MS = 30 * 1000;

// DataSources.Pebble. With the identifier it is the key by which the server knows a minute again.
var DATA_SOURCE = 'pebble';
var APP = 'Nocturne for Pebble';

// PebbleKit JS names a received key as in messageKeys, or by its number.
function field(payload, name) {
  return payload[name] !== undefined ? payload[name] : payload[Key[name]];
}

function record(kind, second, values) {
  var at = new Date(second * 1000);
  values.timestamp = at.toISOString();
  values.utcOffset = -at.getTimezoneOffset();
  values.device = 'Pebble';
  values.app = APP;
  values.dataSource = DATA_SOURCE;
  values.syncIdentifier = kind + ':' + second / MINUTE;
  return values;
}

// The records of one answer: { steps, heartRates }. A minute without data gives none, and neither
// does one without steps: a stored 0 would say no more than no record.
function toRecords(start, steps, heart) {
  var out = { steps: [], heartRates: [] };
  steps.forEach(function (count, i) {
    if (count !== wire.NO_STEPS && count > 0) {
      out.steps.push(record('steps', start + i * MINUTE, { metric: count, source: 0 }));
    }
  });
  heart.forEach(function (bpm, i) {
    if (bpm > 0 && steps[i] !== wire.NO_STEPS) {
      out.heartRates.push(record('heart', start + i * MINUTE, { bpm: bpm, accuracy: 0 }));
    }
  });
  return out;
}

// `deps`: { client, outbox, store, schedule, cancel, now, watch }. `watch()` names the connected watch.
function Health(deps) {
  this._deps = deps;
  this._run = new timers.Run(deps);
  // The second that the watch was asked from, while its answer or the upload of it is awaited.
  this._asked = null;
  this._uploading = false;
  this._lastRound = null;
  this._problem = '';
}

Health.prototype.stop = function () {
  this._run.stop();
  this._asked = null;
  this._uploading = false;
  this._lastRound = null;
  this._problem = '';
};

// The position belongs to the server it was sent to.
Health.prototype.forget = function () {
  this.stop();
  this._deps.store.remove(STATE_KEY);
};

Health.prototype._isOn = function (server) {
  return settings.features(this._deps.store).indexOf(Feature.Health) >= 0 &&
    this._deps.client.allows(server, Feature.Health);
};

// { server, next: { watch: second } }: the minutes of one watch say nothing of another's.
Health.prototype._state = function (server) {
  var state = this._deps.store.get(STATE_KEY);
  return state && state.server === server ? state : { server: server, next: {} };
};

Health.prototype._moveTo = function (server, watch, second) {
  var state = this._state(server);
  state.next[watch] = second;
  this._deps.store.set(STATE_KEY, state);
};

Health.prototype._position = function (server) {
  var now = Math.floor(this._deps.now() / 1000 / MINUTE) * MINUTE;
  var next = this._state(server).next[this._deps.watch()] || 0;
  // Not before the watch's history, nor after a clock that was set back.
  return Math.min(Math.max(next, now - HISTORY_SECONDS), now);
};

// The phone has just heard from the server, so this is a good time for a round, if one is due.
Health.prototype.round = function (server) {
  if (this._asked !== null || !this._isOn(server)) {
    return;
  }
  if (this._lastRound === null || this._deps.now() - this._lastRound >= ROUND_MS) {
    this._lastRound = this._deps.now();
    this._ask(server);
  }
};

Health.prototype._ask = function (server) {
  var self = this;
  var message = {};
  this._server = server;
  this._asked = this._position(server);
  message[Key.HealthFrom] = this._asked;
  this._deps.outbox.send(message);
  // Try again with the next reading, not after a whole round.
  this._run.later(ANSWER_MS, function () {
    self._asked = null;
    self._lastRound = null;
  });
};

// A message from the watch. One that was not asked for is dropped: the person may have turned the
// upload off since.
Health.prototype.received = function (payload) {
  var access = field(payload, 'HealthAccess');
  if (access === undefined || this._asked === null || this._uploading || !this._isOn(this._server)) {
    return;
  }
  if (access !== HealthAccess.Allowed) {
    this._end(access === HealthAccess.Refused
      ? 'The Pebble app does not let this watchface read your health data'
      : 'The watch has no health data. Turn on health tracking in the Pebble app');
    return;
  }

  var self = this;
  var server = this._server;
  var asked = this._asked;
  var watch = this._deps.watch();
  var start = field(payload, 'HealthStart');
  var end = field(payload, 'HealthEnd');
  if (start !== undefined && start < asked - MINUTE) {
    // The answer to an earlier question.
    return;
  }
  if (!(end > asked) || end * 1000 > this._deps.now() + MINUTE * 1000) {
    // Up to date, or a watch clock that is ahead: its minutes would hold the position in the future.
    this._end('');
    return;
  }

  var records = toRecords(start, field(payload, 'HealthSteps') || [], field(payload, 'HealthHeart') || []);
  this._run.stop();
  this._uploading = true;
  this._deps.client.uploadHealth(server, records).then(this._run.only(function () {
    self._moveTo(server, watch, end);
    self._end('');
    if (self._deps.now() / 1000 - end > NEARLY_NOW_SECONDS) {
      self._ask(server);
    }
  }), this._run.only(function (error) {
    self._end(notices.noticeFor(error));
    self._lastRound = null;
  }));
};

Health.prototype._end = function (problem) {
  this._run.stop();
  this._asked = null;
  this._uploading = false;
  this._problem = problem;
};

// For the settings page: what is wrong, or up to when the server has the minutes.
Health.prototype.status = function (server) {
  return {
    problem: this._problem,
    sentTo: (this._state(server).next[this._deps.watch()] || 0) * 1000
  };
};

module.exports = { Health: Health, toRecords: toRecords };
