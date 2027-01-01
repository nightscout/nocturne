// PebbleKit JS entry point: wires the phone's Pebble app events to the feeder.

var Clay = require('@rebble/clay');

var config = require('./config');
var configMessages = require('./config-messages');
var configPage = require('./config-page');
var feeding = require('./feeder');
var http = require('./http');
var nocturne = require('./nocturne');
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
  client: new nocturne.NocturneClient(http.request, store),
  outbox: outbox,
  store: store,
  // A code that the Pebble app makes for this app from the watch's serial number. It stays on the
  // phone. An app that cannot give one keeps one position for all watches.
  watch: function () {
    try {
      return String(Pebble.getWatchToken());
    } catch (e) {
      return '';
    }
  }
});

Pebble.addEventListener('ready', function () {
  var ready = {};
  ready[Key.JsReady] = 1;
  outbox.send(ready);
  feeder.start();
});

Pebble.addEventListener('appmessage', function (e) {
  if (e && e.payload) {
    feeder.received(e.payload);
  }
});

Pebble.addEventListener('showConfiguration', function () {
  clay.meta.userData = {
    Phase: feeding.Phase,
    MessageType: configMessages.MessageType,
    serverKey: settings.SettingKey.ServerUrl,
    Feature: nocturne.Feature,
    features: config.features,
    consents: settings.CONSENTS,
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
