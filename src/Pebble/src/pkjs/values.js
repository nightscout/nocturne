// The values of Nocturne that another watchface can show, as the sources of a Pebble plugin
// (https://developer.repebble.com/guides/plugins/preview/).
//
// To add one, add an entry to VALUES and the same shapes to `pebble.plugin` in package.json, which a
// test compares.

var models = require('./models');
var summary = require('./summary');
var wire = require('./wire');

var GlucoseUnit = models.GlucoseUnit;

// What the guide gives a shortText.
var SHORT = 7;
// As the watch's own rule (state.rs): a reading dated further ahead is not shown as current.
var FUTURE_TOLERANCE_MS = 5 * 60 * 1000;

var UNIT_TEXT = {};
UNIT_TEXT[GlucoseUnit.MgDl] = 'mg/dL';
UNIT_TEXT[GlucoseUnit.Mmol] = 'mmol/L';

var TREND_WORDS = {};
TREND_WORDS[wire.Trend.TripleUp] = ['Up fast', 'Rising very fast'];
TREND_WORDS[wire.Trend.DoubleUp] = ['Up fast', 'Rising fast'];
TREND_WORDS[wire.Trend.SingleUp] = ['Up', 'Rising'];
TREND_WORDS[wire.Trend.FortyFiveUp] = ['Up slow', 'Rising slowly'];
TREND_WORDS[wire.Trend.Flat] = ['Steady', 'Steady'];
TREND_WORDS[wire.Trend.FortyFiveDown] = ['Dn slow', 'Falling slowly'];
TREND_WORDS[wire.Trend.SingleDown] = ['Down', 'Falling'];
TREND_WORDS[wire.Trend.DoubleDown] = ['Dn fast', 'Falling fast'];
TREND_WORDS[wire.Trend.TripleDown] = ['Dn fast', 'Falling very fast'];

var BAND_WORDS = {};
BAND_WORDS[wire.Band.UrgentLow] = ['LOW!', 'Urgent low'];
BAND_WORDS[wire.Band.Low] = ['Low', 'Low'];
BAND_WORDS[wire.Band.InRange] = ['Target', 'In range'];
BAND_WORDS[wire.Band.High] = ['High', 'High'];
BAND_WORDS[wire.Band.UrgentHigh] = ['HIGH!', 'Urgent high'];

function isNumber(value) {
  return typeof value === 'number' && isFinite(value);
}

// The first candidate that fits a shortText, or null. None is ever cut: a part of a number is another
// number.
function shortest(candidates) {
  for (var i = 0; i < candidates.length; i++) {
    if (candidates[i].length <= SHORT) {
      return candidates[i];
    }
  }
  return null;
}

function words(pair) {
  return pair ? { shortText: { text: pair[0] }, longText: { text: pair[1] } } : null;
}

function timestamp(mills) {
  return isNumber(mills) && mills > 0 ? { timestamp: { value: Math.floor(mills / 1000) } } : null;
}

// An amount with its unit: "1.35U", or "1.3U", "1U" and the bare number as the room gets less.
function amount(value, unit, places) {
  if (!isNumber(value)) {
    return null;
  }
  var texts = [];
  for (var i = places; i >= 0; i--) {
    texts.push(value.toFixed(i).replace(/^-(0(\.0+)?)$/, '$1') + unit);
  }
  var shape = {
    longText: { text: texts[0].slice(0, -unit.length) + ' ' + unit },
    numericValue: { value: Number(value.toFixed(places)), unit: unit }
  };
  var short = shortest(texts);
  if (short) {
    shape.shortText = { text: short };
  }
  return shape;
}

function glucoseNumber(mgdl, unit) {
  return Number(summary.formatGlucose(mgdl, unit));
}

function glucose(mgdl, unit) {
  if (!isNumber(mgdl)) {
    return null;
  }
  var text = summary.formatGlucose(mgdl, unit);
  return {
    shortText: { text: text },
    longText: { text: text + ' ' + UNIT_TEXT[unit] },
    numericValue: { value: glucoseNumber(mgdl, unit), unit: UNIT_TEXT[unit] }
  };
}

function readingHolds(s) {
  return s.current.mills + summary.staleAfterSeconds(s) * 1000;
}

// What the server does not date itself: as true as its answer, for as long as a reading is.
function answerHolds(s) {
  return (s.serverMills || s.current.mills) + summary.staleAfterSeconds(s) * 1000;
}

function pastRange(s) {
  return summary.PAST_RANGE_TEXT[s.current.outsideSensorRange];
}

// Each value: its `name` as the property; the `shapes` it can have; `holds(summary)`, the last
// instant of the server's clock at which it is true, or nothing when it has no end; and
// `read(summary, unit)`, its shapes now, or null when it is not known.
var VALUES = [
  {
    name: 'glucose',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: readingHolds,
    read: function (s, unit) {
      // Past what the sensor can measure there is no number, only the side.
      var past = pastRange(s);
      return past ? words([past, past]) : glucose(s.current.sgv, unit);
    }
  },
  {
    name: 'glucose_change',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: readingHolds,
    read: function (s, unit) {
      var text = summary.formatDelta(s.current.delta, unit);
      return text && !pastRange(s) ? {
        shortText: { text: text },
        longText: { text: text + ' ' + UNIT_TEXT[unit] },
        numericValue: { value: Number(text), unit: UNIT_TEXT[unit] }
      } : null;
    }
  },
  {
    name: 'glucose_trend',
    shapes: ['shortText', 'longText'],
    holds: readingHolds,
    read: function (s) {
      return pastRange(s) && s.current.direction === 'Flat'
        ? null : words(TREND_WORDS[models.trendOf(s.current.direction)]);
    }
  },
  {
    name: 'glucose_range',
    shapes: ['shortText', 'longText'],
    holds: readingHolds,
    read: function (s) { return words(BAND_WORDS[models.bandOf(s.current.status)]); }
  },
  {
    name: 'glucose_history',
    shapes: ['series.numericValue'],
    holds: readingHolds,
    read: function (s, unit) {
      var end = Math.floor(s.current.mills / 1000);
      return {
        series: {
          start: end - (wire.GRAPH_SLOTS - 1) * wire.SLOT_SECONDS,
          stepSec: wire.SLOT_SECONDS,
          numericValue: {
            values: summary.slots(s).map(function (mgdl) {
              return mgdl === null ? null : glucoseNumber(mgdl, unit);
            }),
            unit: UNIT_TEXT[unit]
          }
        }
      };
    }
  },
  {
    // Without an end, so that a face can say how old the last reading is.
    name: 'reading_time',
    shapes: ['timestamp'],
    read: function (s) { return timestamp(s.current.mills); }
  },
  {
    name: 'target_low',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: answerHolds,
    read: function (s, unit) { return s.thresholds ? glucose(s.thresholds.low, unit) : null; }
  },
  {
    name: 'target_high',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: answerHolds,
    read: function (s, unit) { return s.thresholds ? glucose(s.thresholds.high, unit) : null; }
  },
  {
    name: 'insulin_on_board',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: function (s) { return s.iobDetail ? s.iobDetail.holdsUntilMills : readingHolds(s); },
    read: function (s) { return s.iobKnown ? amount(s.iob, 'U', 2) : null; }
  },
  {
    name: 'carbs_on_board',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: function (s) { return s.cobDetail ? s.cobDetail.holdsUntilMills : readingHolds(s); },
    read: function (s) { return s.cobKnown ? amount(s.cob, 'g', 0) : null; }
  },
  {
    name: 'basal_rate',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: function (s) { return s.basal ? s.basal.holdsUntilMills : 0; },
    read: function (s) { return s.basal ? amount(s.basal.rate, 'U/h', 2) : null; }
  },
  {
    // A dose that the person took since the last answer is not in it, so an old one must not stay.
    name: 'long_acting_dose',
    shapes: ['shortText', 'longText', 'numericValue'],
    holds: answerHolds,
    read: function (s) { return s.basalInjection ? amount(s.basalInjection.units, 'U', 1) : null; }
  },
  {
    name: 'long_acting_time',
    shapes: ['timestamp'],
    holds: answerHolds,
    read: function (s) { return s.basalInjection ? timestamp(s.basalInjection.mills) : null; }
  }
];

// The values that are true at `nowMills` of the server's clock, of the `names` asked for, or all: { properties, holdsUntil }, the second
// being the first instant at which one of them ends, or null when none does. A value past its end is
// left out, never given as it was.
function read(s, unit, nowMills, names) {
  var out = { properties: {}, holdsUntil: null };
  if (!s || !summary.hasValue(s.current) || s.current.mills > nowMills + FUTURE_TOLERANCE_MS) {
    return out;
  }
  VALUES.forEach(function (value) {
    if (names && names.indexOf(value.name) < 0) {
      return;
    }
    var holds = value.holds ? value.holds(s) : null;
    if (holds !== null && !(holds > nowMills)) {
      return;
    }
    var shapes = value.read(s, unit);
    if (!shapes) {
      return;
    }
    out.properties[value.name] = shapes;
    if (holds !== null) {
      out.holdsUntil = out.holdsUntil === null ? holds : Math.min(out.holdsUntil, holds);
    }
  });
  return out;
}

module.exports = { VALUES: VALUES, read: read, shortest: shortest };
