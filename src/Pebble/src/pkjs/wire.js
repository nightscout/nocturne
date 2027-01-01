// What the phone and the watch say to each other. contract.json is the one definition: this bundle
// reads it, and the watch's Rust, package.json, the README and Prelude are tested against it.

var contract = require('./contract.json');

// The AppMessage keys by name.
var Key = {};
Object.keys(contract.keys).forEach(function (name) { Key[name] = contract.keys[name].id; });

// `text` as much as the watch keeps of it: whole characters, in the bytes of `key` less the NUL. A
// message over the watch's inbox is dropped with all that is in it.
function fit(key, text) {
  var name = Object.keys(Key).filter(function (one) { return Key[one] === key; })[0];
  var room = contract.keys[name].bytes - 1;
  var out = '';
  var parts = text.match(/[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\uD800-\uDFFF]/g) || [];
  for (var i = 0; i < parts.length; i++) {
    room -= encodeURIComponent(parts[i]).replace(/%../g, '_').length;
    if (room < 0) {
      break;
    }
    out += parts[i];
  }
  return out;
}

module.exports = {
  fit: fit,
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
