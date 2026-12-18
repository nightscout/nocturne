// The values the watch reads. Each table mirrors an enum in nocturne-pebble-core (watch/core/src),
// and test/wire.test.js holds them to it.

// The AppMessage keys by name, numbered from package.json's messageKeys; core's `Key`.
var Key = require('message_keys');

// state.rs `Trend`.
var Trend = Object.freeze({
  None: 0,
  TripleUp: 1,
  DoubleUp: 2,
  SingleUp: 3,
  FortyFiveUp: 4,
  Flat: 5,
  FortyFiveDown: 6,
  SingleDown: 7,
  DoubleDown: 8,
  TripleDown: 9
});

// state.rs `Band`.
var Band = Object.freeze({
  Unknown: 0,
  UrgentLow: 1,
  Low: 2,
  InRange: 3,
  High: 4,
  UrgentHigh: 5
});

// state.rs `Source`.
var Source = Object.freeze({
  None: 0,
  Nocturne: 1,
  Prelude: 2
});

// state.rs `AlertLevel`.
var AlertLevel = Object.freeze({
  None: 0,
  Info: 1,
  Warning: 2,
  Urgent: 3
});

// state.rs `GRAPH_SLOTS`.
var GRAPH_SLOTS = 36;

module.exports = {
  Key: Key,
  Trend: Trend,
  Band: Band,
  Source: Source,
  AlertLevel: AlertLevel,
  GRAPH_SLOTS: GRAPH_SLOTS
};
