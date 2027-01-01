// PebbleKit JS entry point: wires the phone's Pebble app events to the feeder.

var Clay = require('@rebble/clay');

var config = require('./config');
var configMessages = require('./config-messages');
var configPage = require('./config-page');
var feeding = require('./feeder');
var http = require('./http');
var NocturneClient = require('./nocturne').NocturneClient;
var Outbox = require('./outbox');
var settings = require('./settings');
var store = require('./store');
var wire = require('./wire');

var Key = wire.Key;

// The settings are the phone's own: nothing on the watch reads them, so Clay sends none.
var clay = new Clay(config.items, configPage, { autoHandleEvents: false });

var outbox = new Outbox(function (message, onSuccess, onFailure) {
  Pebble.sendAppMessage(message, onSuccess, onFailure);
});

var feeder = new feeding.Feeder({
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
  clay.meta.userData = {
    Phase: feeding.Phase,
    MessageType: configMessages.MessageType,
    serverKey: settings.SettingKey.ServerUrl,
    features: config.features,
    buttonId: settings.ItemId.SignInButton,
    statusId: settings.ItemId.SignInStatus,
    status: feeder.signInStatus()
  };
  Pebble.openURL(clay.generateUrl());
});

// From the open settings page.
Pebble.addEventListener('configmessage', function (e) {
  e.respond(configMessages.answer(feeder, e.data));
});

Pebble.addEventListener('webviewclosed', function (e) {
  if (!e || !e.response) {
    return;
  }
  var previousServer = feeder.server();
  clay.getSettings(e.response, false);
  feeder.settingsSaved(previousServer);
});
