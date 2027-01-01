// The Nocturne plugin: gives the values of pkjs/values.js to other watchfaces. It runs in the Pebble
// app beside PebbleKit JS and shares its storage, so the sign-in of the watchface is the plugin's too.

var NocturneClient = require('../pkjs/nocturne').NocturneClient;
var store = require('../pkjs/store');
var request = require('./request');
var Source = require('./source');

function now() {
  return Date.now();
}

var source = new Source({ client: new NocturneClient(request, store, now), store: store, now: now });

Pebble.registerSourceHandler(function (asked, respond) {
  return source.answer(asked.properties).then(function (answer) { respond.data(answer); });
});
