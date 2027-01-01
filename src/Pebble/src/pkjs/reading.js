// Reads the summary from a server the person is signed in to, each time a new reading is due.

var nocturne = require('./nocturne');
var settings = require('./settings');
var summary = require('./summary');
var timers = require('./timers');

var UnitsSetting = settings.UnitsSetting;

var SUMMARY_HOURS = 3;
var RETRY_MS = 60 * 1000;
// An alert need not come with a reading, and the delay of the watch is the time between two reads.
var ALERTS_POLL_MS = 60 * 1000;
var UNITS_KEY = 'nocturne.units';
var UNITS_MAX_AGE_MS = 60 * 60 * 1000;

// `deps`: { client, store, schedule, cancel, now } and what it reports: `onSummary(summary, unit)`,
// `onFailure(error)` and `onSignedOut()`.
function Reading(deps) {
  this._deps = deps;
  this._run = new timers.Run(deps);
  this._server = '';
  this._underWay = false;
}

Reading.prototype.stop = function () {
  this._run.stop();
  this._underWay = false;
};

Reading.prototype.start = function (server) {
  this.stop();
  this._server = server;
  this.now();
};

// Reads now rather than when the next reading is due. A read under way answers anyway.
Reading.prototype.now = function () {
  if (this._underWay) {
    return;
  }
  var self = this;
  var deps = this._deps;
  var again = function () { self.now(); };
  this._underWay = true;
  Promise.all([deps.client.summary(this._server, SUMMARY_HOURS), this._unit()]).then(
    this._run.only(function (results) {
      self._underWay = false;
      var alerts = settings.features(deps.store).indexOf(nocturne.Feature.Alerts) >= 0;
      self._run.later(
        summary.nextPollDelay(results[0], deps.now(), alerts ? ALERTS_POLL_MS : undefined), again);
      deps.onSummary(results[0], results[1]);
    }),
    this._run.only(function (error) {
      self._underWay = false;
      if (error instanceof nocturne.SignedOutError) {
        self.stop();
        deps.onSignedOut();
        return;
      }
      self._run.later(RETRY_MS, again);
      deps.onFailure(error);
    }));
};

// The unit to show glucose in: the setting, or the server's own, read at most hourly.
Reading.prototype._unit = function () {
  var deps = this._deps;
  var server = this._server;
  var setting = settings.read(deps.store).units;
  if (setting !== UnitsSetting.Server) {
    return Promise.resolve(setting);
  }
  var cached = deps.store.get(UNITS_KEY);
  if (cached && cached.server !== server) {
    cached = null;
  }
  if (cached && deps.now() - cached.at < UNITS_MAX_AGE_MS) {
    return Promise.resolve(cached.unit);
  }
  return deps.client.units(server).then(function (unit) {
    deps.store.set(UNITS_KEY, { server: server, unit: unit, at: deps.now() });
    return unit;
  }, function (error) {
    if (cached) {
      return cached.unit;
    }
    throw error;
  });
};

// A sign-out: the next person's server may use another unit.
Reading.prototype.forgetUnit = function () {
  this._deps.store.remove(UNITS_KEY);
};

module.exports = Reading;
