// What the phone and the watch say to each other. contract.json is the one definition: this bundle
// reads it, and the watch's Rust, package.json, the README and Prelude are tested against it.

var contract = require('./contract.json');

// The AppMessage keys by name.
var Key = {};
Object.keys(contract.keys).forEach(function (name) { Key[name] = contract.keys[name].id; });

module.exports = {
  Key: Object.freeze(Key),
  Trend: Object.freeze(contract.enums.Trend),
  Band: Object.freeze(contract.enums.Band),
  Source: Object.freeze(contract.enums.Source),
  AlertLevel: Object.freeze(contract.enums.AlertLevel),
  HealthAccess: Object.freeze(contract.enums.HealthAccess),
  NO_STEPS: contract.noSteps,
  GRAPH_SLOTS: contract.keys.Graph.bytes,
  SLOT_SECONDS: contract.slotSeconds,
  DEFAULT_STALE_AFTER_SECONDS: contract.defaultStaleAfterSeconds
};
