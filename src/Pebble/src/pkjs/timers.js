// The platform's timers, safe to keep as an object's property. A browser's own functions throw
// "Illegal invocation" when they are called as a method of anything but the window, and PebbleKit JS
// runs in a web view on Android.

module.exports = {
  schedule: function (callback, ms) { return setTimeout(callback, ms); },
  cancel: function (id) { clearTimeout(id); }
};
