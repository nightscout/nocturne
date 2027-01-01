// The platform's timers, safe to keep as an object's property. A browser's own functions throw
// "Illegal invocation" when they are called as a method of anything but the window, and PebbleKit JS
// runs in a web view on Android.

function schedule(callback, ms) {
  return setTimeout(callback, ms);
}

function cancel(id) {
  clearTimeout(id);
}

// One piece of work that waits, asks and waits again. `start` and `stop` end what went before:
// an answer or a timer of an earlier run does nothing when it goes through `only` or `later`.
function Run(scheduler) {
  this._schedule = scheduler.schedule;
  this._cancel = scheduler.cancel;
  this._id = 0;
  this._timer = null;
}

Run.prototype.stop = function () {
  this._id++;
  this._cancel(this._timer);
  this._timer = null;
};

// `callback`, for as long as this run is the current one.
Run.prototype.only = function (callback) {
  var self = this;
  var id = this._id;
  return function () {
    return id === self._id ? callback.apply(null, arguments) : undefined;
  };
};

// Calls `callback` after `ms`, instead of what was waiting.
Run.prototype.later = function (ms, callback) {
  var self = this;
  this._cancel(this._timer);
  this._timer = this._schedule(this.only(function () {
    self._timer = null;
    callback();
  }), ms);
};

module.exports = { schedule: schedule, cancel: cancel, Run: Run };
