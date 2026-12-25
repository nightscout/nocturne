// The Nocturne enums this app reads, as the API serializes them (by member name), mapped to what
// the watch shows. Each table mirrors a C# enum in src/Core/Nocturne.Core.Models, and
// test/models.test.js holds them to it.

var wire = require('./wire');

// Direction.cs, to the watch's arrows. The not-a-direction members draw no arrow.
var DirectionTrend = Object.freeze({
  NONE: wire.Trend.None,
  TripleUp: wire.Trend.TripleUp,
  DoubleUp: wire.Trend.DoubleUp,
  SingleUp: wire.Trend.SingleUp,
  FortyFiveUp: wire.Trend.FortyFiveUp,
  Flat: wire.Trend.Flat,
  FortyFiveDown: wire.Trend.FortyFiveDown,
  SingleDown: wire.Trend.SingleDown,
  DoubleDown: wire.Trend.DoubleDown,
  TripleDown: wire.Trend.TripleDown,
  NotComputable: wire.Trend.None,
  RateOutOfRange: wire.Trend.None,
  CgmError: wire.Trend.None
});

// V4/GlucoseStatus.cs, to the watch's bands. The watch judges staleness against its own clock
// from StaleAfter, so a reading the server already calls stale has no band to show.
var GlucoseStatusBand = Object.freeze({
  Unknown: wire.Band.Unknown,
  Stale: wire.Band.Unknown,
  UrgentLow: wire.Band.UrgentLow,
  Low: wire.Band.Low,
  InRange: wire.Band.InRange,
  High: wire.Band.High,
  UrgentHigh: wire.Band.UrgentHigh
});

// V4/GlucoseUnit.cs.
var GlucoseUnit = Object.freeze({
  MgDl: 'MgDl',
  Mmol: 'Mmol'
});

// GlucoseConstants.MgdlPerMmol.
var MGDL_PER_MMOL = 18.0182;

function lookup(table, name, fallback) {
  return Object.prototype.hasOwnProperty.call(table, name) ? table[name] : fallback;
}

function trendOf(direction) {
  return lookup(DirectionTrend, direction, wire.Trend.None);
}

function bandOf(status) {
  return lookup(GlucoseStatusBand, status, wire.Band.Unknown);
}

// The `units` setting of /api/v1/status ("mmol", "mg/dl", ...) as a GlucoseUnit; null for no unit.
function parseGlucoseUnit(value) {
  var text = String(value || '');
  if (/mmol/i.test(text)) {
    return GlucoseUnit.Mmol;
  }
  return /mg/i.test(text) ? GlucoseUnit.MgDl : null;
}

module.exports = {
  DirectionTrend: DirectionTrend,
  GlucoseStatusBand: GlucoseStatusBand,
  GlucoseUnit: GlucoseUnit,
  MGDL_PER_MMOL: MGDL_PER_MMOL,
  trendOf: trendOf,
  bandOf: bandOf,
  parseGlucoseUnit: parseGlucoseUnit
};
