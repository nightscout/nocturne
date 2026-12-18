// PebbleKit JS entry point: wires the phone's Pebble app events to the feeder.

var Clay = require('@rebble/clay');

var clayConfig = require('./config');
var Feeder = require('./feeder').Feeder;
var http = require('./http');
var NocturneClient = require('./nocturne').NocturneClient;
var Outbox = require('./outbox');
var store = require('./store');
var wire = require('./wire');

var Key = wire.Key;

// The settings are the phone's own: nothing on the watch reads them, so Clay sends none.
var clay = new Clay(clayConfig, null, { autoHandleEvents: false });

var outbox = new Outbox(function (message, onSuccess, onFailure) {
  Pebble.sendAppMessage(message, onSuccess, onFailure);
});

var feeder = new Feeder({
  client: new NocturneClient(http.request, store),
  outbox: outbox,
  store: store
});

// PebbleKit JS reports a received key by its name in messageKeys, or by number.
function received(payload, key) {
  if (payload[key] !== undefined) {
    return true;
  }
  return Object.keys(Key).some(function (name) {
    return Key[name] === key && payload[name] !== undefined;
  });
}

Pebble.addEventListener('ready', function () {
  var ready = {};
  ready[Key.JsReady] = 1;
  outbox.send(ready);
  feeder.start();
});

Pebble.addEventListener('appmessage', function (e) {
  if (e && e.payload && received(e.payload, Key.Refresh)) {
    feeder.refresh();
  }
});

Pebble.addEventListener('showConfiguration', function () {
  Pebble.openURL(clay.generateUrl());
});

Pebble.addEventListener('webviewclosed', function (e) {
  if (!e || !e.response) {
    return;
  }
  var previousServer = feeder.server();
  clay.getSettings(e.response, false);
  feeder.settingsSaved(previousServer);
});
