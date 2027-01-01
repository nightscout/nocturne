// Maps Nocturne's GET /api/v4/summary to the watch's AppMessage. The server classifies the reading
// and resolves its bounds; this module only formats them for display in the reader's units. Wire
// contract: src/Pebble/README.md.

var wire = require('./wire');
var models = require('./models');

var Key = wire.Key;
var GlucoseUnit = models.GlucoseUnit;

var SLOT_MILLS = wire.SLOT_SECONDS * 1000;

function isNumber(value) {
  return typeof value === 'number' && isFinite(value);
}

function roundTo(value, places) {
  var factor = Math.pow(10, places);
  return Math.round(value * factor) / factor;
}

function formatGlucose(mgdl, unit) {
  return unit === GlucoseUnit.Mmol
    ? roundTo(mgdl / models.MGDL_PER_MMOL, 1).toFixed(1)
    : String(Math.round(mgdl));
}

function formatDelta(mgdl, unit) {
  if (!isNumber(mgdl)) {
    return '';
  }
  var text = formatGlucose(mgdl, unit);
  if (text === '-0' || text === '-0.0') {
    text = text.substring(1);
  }
  return text.charAt(0) === '-' ? text : '+' + text;
}

function formatLoop(summary) {
  var parts = [];
  if (summary.iobKnown && isNumber(summary.iob)) {
    parts.push('IOB ' + roundTo(summary.iob, 2).toFixed(2) + 'U');
  }
  if (summary.cobKnown && isNumber(summary.cob)) {
    parts.push('COB ' + Math.round(summary.cob) + 'g');
  }
  return parts.join('  ');
}

// An older server sends a reading without a value as 0.
function hasValue(reading) {
  return !!reading && isNumber(reading.sgv) && reading.sgv > 0 && isNumber(reading.mills);
}

function staleAfterSeconds(summary) {
  // A server from before `staleAfterMills` does not send it.
  return isNumber(summary.staleAfterMills) && summary.staleAfterMills > 0
    ? Math.round(summary.staleAfterMills / 1000)
    : wire.DEFAULT_STALE_AFTER_SECONDS;
}

// The glucose of each five-minute slot in mg/dL, oldest first, the last at the current reading; null
// for a slot with no reading.
function slots(summary) {
  var current = summary.current;
  var out = [];
  for (var i = 0; i < wire.GRAPH_SLOTS; i++) {
    out.push(null);
  }
  var readings = (summary.history || []).slice();
  readings.sort(function (a, b) { return a.mills - b.mills; });
  readings.push(current);

  readings.forEach(function (reading) {
    if (!hasValue(reading) || reading.mills > current.mills) {
      return;
    }
    var index = wire.GRAPH_SLOTS - 1 - Math.round((current.mills - reading.mills) / SLOT_MILLS);
    if (index >= 0) {
      out[index] = reading.sgv;
    }
  });
  return out;
}

// The slots as the watch takes them, one byte each: mg/dL halved, so 1..255 spans 2..510 mg/dL; 0 marks
// a slot with no reading.
function graphSlots(summary) {
  return slots(summary).map(function (mgdl) {
    return mgdl === null ? 0 : Math.max(1, Math.min(255, Math.round(mgdl / 2)));
  });
}

// What a CGM shows for a reading past what its sensor can measure; `sgv` is then a stand-in.
var PAST_RANGE_TEXT = Object.freeze({ Below: 'LOW', Above: 'HIGH' });

// The message for the watch, keyed by message key, or null when there is no reading.
function toWatchMessage(summary, unit) {
  if (!summary || !hasValue(summary.current)) {
    return null;
  }
  var current = summary.current;
  var readingTime = Math.floor(current.mills / 1000);
  var thresholds = summary.thresholds;

  var message = {};
  message[Key.Source] = wire.Source.Nocturne;
  message[Key.ReadingTime] = readingTime;
  var pastRange = PAST_RANGE_TEXT[current.outsideSensorRange];
  message[Key.ValueText] = pastRange || formatGlucose(current.sgv, unit);
  message[Key.DeltaText] = formatDelta(current.delta, unit);
  // A flat arrow beside LOW or HIGH would say that glucose holds still, which the sensor cannot know.
  message[Key.Trend] = pastRange && current.direction === 'Flat' ? wire.Trend.None : models.trendOf(current.direction);
  message[Key.Status] = models.bandOf(current.status);
  message[Key.StaleAfter] = staleAfterSeconds(summary);
  message[Key.Graph] = graphSlots(summary);
  message[Key.GraphEnd] = readingTime;
  message[Key.RangeLow] = thresholds && isNumber(thresholds.low) ? Math.round(thresholds.low) : 0;
  message[Key.RangeHigh] = thresholds && isNumber(thresholds.high) ? Math.round(thresholds.high) : 0;
  message[Key.LoopText] = formatLoop(summary);
  return message;
}

// When to read again: just after the next reading should have reached the server, and within
// `longest` milliseconds when that is given.
function nextPollDelay(summary, nowMills, longest) {
  var MIN = 30 * 1000;
  var MAX = longest || 5 * 60 * 1000;
  var OVERDUE = 60 * 1000;
  if (!summary || !summary.current || !isNumber(summary.current.mills)) {
    return OVERDUE;
  }
  var expected = summary.current.mills + SLOT_MILLS + 30 * 1000;
  var delay = expected - nowMills;
  if (delay < MIN) {
    return OVERDUE;
  }
  return Math.min(delay, MAX);
}

module.exports = {
  formatGlucose: formatGlucose,
  formatDelta: formatDelta,
  formatLoop: formatLoop,
  hasValue: hasValue,
  staleAfterSeconds: staleAfterSeconds,
  slots: slots,
  graphSlots: graphSlots,
  PAST_RANGE_TEXT: PAST_RANGE_TEXT,
  toWatchMessage: toWatchMessage,
  nextPollDelay: nextPollDelay
};
