// One AppMessage in flight at a time. What waits is merged into one message, newest keys winning,
// since every key carries state rather than an event; a failed send retries with backoff.

var timers = require('./timers');

var RETRIES = 3;
var RETRY_MS = 1000;

function merge(older, newer) {
  var out = {};
  [older, newer].forEach(function (source) {
    if (!source) return;
    Object.keys(source).forEach(function (key) { out[key] = source[key]; });
  });
  return out;
}

// `send(message, onSuccess, onFailure)` is Pebble.sendAppMessage's shape.
function Outbox(send, schedule) {
  // Called when a message is given up after its retries.
  this.onDropped = function () {};
  this._send = send;
  this._schedule = schedule || timers.schedule;
  this._pending = null;
  this._inFlight = false;
  this._waiting = false;
  this._attempt = 0;
  // Bumped by `replace`: a failed message sent before it is not retried.
  this._epoch = 0;
}

Outbox.prototype.send = function (message) {
  this._pending = merge(this._pending, message);
  this._flush();
};

// Drops what waits, and a failed message's retry, for `message`: what waited belongs to a feed that
// has ended. Messages sent after it merge behind it as usual.
Outbox.prototype.replace = function (message) {
  this._epoch++;
  this._attempt = 0;
  this._pending = merge(null, message);
  this._flush();
};

Outbox.prototype._flush = function () {
  if (this._inFlight || this._waiting || !this._pending) {
    return;
  }
  var self = this;
  var message = this._pending;
  var epoch = this._epoch;
  this._pending = null;
  this._inFlight = true;

  this._send(message, function () {
    self._inFlight = false;
    self._attempt = 0;
    self._flush();
  }, function () {
    self._inFlight = false;
    if (epoch !== self._epoch) {
      self._attempt = 0;
      self._flush();
      return;
    }
    self._attempt++;
    if (self._attempt > RETRIES) {
      self._attempt = 0;
      self.onDropped();
      self._flush();
      return;
    }
    self._pending = merge(message, self._pending);
    self._waiting = true;
    self._schedule(function () {
      self._waiting = false;
      self._flush();
    }, RETRY_MS * Math.pow(2, self._attempt - 1));
  });
};

module.exports = Outbox;
