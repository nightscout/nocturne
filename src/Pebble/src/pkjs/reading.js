// Reads the summary from a server the person is signed in to, each time a new reading is due.

var nocturne = require('./nocturne');
var settings = require('./settings');
var summary = require('./summary');
var timers = require('./timers');
var units = require('./units');

var SUMMARY_HOURS = 3;
var RETRY_MS = 60 * 1000;
// An alert need not come with a reading, and the delay of the watch is the time between two reads.
var ALERTS_POLL_MS = 60 * 1000;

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
  Promise.all([deps.client.summary(this._server, SUMMARY_HOURS), units.read(deps, this._server)]).then(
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

module.exports = Reading;
