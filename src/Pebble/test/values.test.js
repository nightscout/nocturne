const test = require('node:test');
const assert = require('node:assert/strict');
const values = require('../src/pkjs/values');
const { GlucoseUnit } = require('../src/pkjs/models');
const manifest = require('../package.json').pebble.plugin;

const NOW = Date.UTC(2026, 11, 10, 12, 0, 0);
const MINUTE = 60 * 1000;
const STALE = 12 * MINUTE;

function response(overrides) {
  return Object.assign({
    current: { sgv: 117, direction: 'FortyFiveUp', delta: 3.6, mills: NOW, status: 'InRange' },
    history: [{ sgv: 110, mills: NOW - 10 * MINUTE }],
    iob: 1.234, iobKnown: true, iobDetail: { holdsUntilMills: NOW + 30 * MINUTE },
    cob: 12.4, cobKnown: true, cobDetail: { holdsUntilMills: NOW + 20 * MINUTE },
    basal: { rate: 0.85, holdsUntilMills: NOW + 40 * MINUTE },
    basalInjection: { units: 14, mills: NOW - 600 * MINUTE },
    thresholds: { low: 70, high: 180 },
    staleAfterMills: STALE
  }, overrides);
}
const read = (s, unit = GlucoseUnit.MgDl, now = NOW) => values.read(s, unit, now);
const short = (s, unit, now) => Object.fromEntries(Object.entries(read(s, unit, now).properties)
  .filter(([, shapes]) => shapes.shortText).map(([name, shapes]) => [name, shapes.shortText.text]));

test('package.json declares each value with its shapes, and no other', () => {
  const declared = { ...manifest.sources[0].properties };
  delete declared.name;
  assert.deepEqual(declared, Object.fromEntries(values.VALUES.map((value) => [value.name, value.shapes])));
});

test('a value has only the shapes it declares', () => {
  const { properties } = read(response());
  assert.deepEqual(Object.keys(properties).sort(), values.VALUES.map((value) => value.name).sort());
  for (const value of values.VALUES) {
    const given = properties[value.name].series
      ? Object.keys(properties[value.name].series).filter((key) => !['start', 'stepSec'].includes(key)).map((key) => `series.${key}`)
      : Object.keys(properties[value.name]);
    assert.deepEqual(given.sort(), [...value.shapes].sort(), value.name);
  }
});

test('the values are in the unit of the person', () => {
  const mgdl = read(response()).properties;
  assert.deepEqual(mgdl.glucose, { shortText: { text: '117' }, longText: { text: '117 mg/dL' }, numericValue: { value: 117, unit: 'mg/dL' } });
  const mmol = read(response(), GlucoseUnit.Mmol).properties;
  assert.deepEqual(mmol.glucose, { shortText: { text: '6.5' }, longText: { text: '6.5 mmol/L' }, numericValue: { value: 6.5, unit: 'mmol/L' } });
  assert.deepEqual(mmol.glucose_change.numericValue, { value: 0.2, unit: 'mmol/L' });
  assert.equal(mmol.target_high.shortText.text, '10.0');
  assert.deepEqual(mmol.glucose_history.series.numericValue.values.slice(-3), [6.1, null, 6.5]);
  assert.equal(mmol.glucose_history.series.start + 35 * 300, NOW / 1000);
});

test('after the stale time of the reading, counted from the reading, its values are gone', () => {
  const late = response({ serverMills: NOW + 11 * MINUTE });
  assert.equal(read(late, GlucoseUnit.MgDl, NOW + STALE - 1).properties.glucose.shortText.text, '117');
  assert.equal(read(late, GlucoseUnit.MgDl, NOW + 11 * MINUTE).holdsUntil, NOW + STALE);
  const gone = read(late, GlucoseUnit.MgDl, NOW + STALE).properties;
  for (const name of ['glucose', 'glucose_change', 'glucose_trend', 'glucose_range', 'glucose_history']) {
    assert.equal(gone[name], undefined, name);
  }
  assert.equal(gone.reading_time.timestamp.value, NOW / 1000);
});

test('insulin and carbs end when the server says, or with the reading when it does not say', () => {
  assert.equal(read(response(), GlucoseUnit.MgDl, NOW + 20 * MINUTE).properties.carbs_on_board, undefined);
  assert.equal(read(response(), GlucoseUnit.MgDl, NOW + 20 * MINUTE).properties.insulin_on_board.shortText.text, '1.23U');
  const older = response({ iobDetail: undefined });
  assert.equal(read(older, GlucoseUnit.MgDl, NOW + STALE).properties.insulin_on_board, undefined);
});

test('the last long-acting dose and the targets end with the answer, not with the reading', () => {
  const names = ['long_acting_dose', 'long_acting_time', 'target_low', 'target_high'];
  const s = response({ serverMills: NOW + 11 * MINUTE });
  const held = read(s, GlucoseUnit.MgDl, NOW + 22 * MINUTE).properties;
  const gone = read(s, GlucoseUnit.MgDl, NOW + 11 * MINUTE + STALE).properties;
  for (const name of names) {
    assert.notEqual(held[name], undefined, name);
    assert.equal(gone[name], undefined, name);
  }
});

test('only the values that were asked for are given, and only they set the end', () => {
  const s = response({ basal: { rate: 1, holdsUntilMills: NOW + 15000 } });
  assert.equal(read(s).holdsUntil, NOW + 15000);
  const asked = values.read(s, GlucoseUnit.MgDl, NOW, ['glucose']);
  assert.deepEqual(Object.keys(asked.properties), ['glucose']);
  assert.equal(asked.holdsUntil, NOW + STALE);
});

test('what is not known is left out, and is never 0', () => {
  const { properties } = read(response({ iob: 0, iobKnown: false, cob: 0, cobKnown: false, basal: null, basalInjection: null, thresholds: null }));
  for (const name of ['insulin_on_board', 'carbs_on_board', 'basal_rate', 'long_acting_dose', 'long_acting_time', 'target_low', 'target_high']) {
    assert.equal(properties[name], undefined, name);
  }
  assert.equal(short(response({ cob: 0 })).carbs_on_board, '0g', 'a known 0 is one');
});

test('a reading past the range of the sensor has the word and no number', () => {
  const { properties } = read(response({ current: { sgv: 401, mills: NOW, direction: 'Flat', delta: 1, status: 'UrgentHigh', outsideSensorRange: 'Above' } }));
  assert.deepEqual(properties.glucose, { shortText: { text: 'HIGH' }, longText: { text: 'HIGH' } });
  assert.equal(properties.glucose_change, undefined);
  assert.equal(properties.glucose_trend, undefined);
});

test('a reading from the future, or none, gives no values', () => {
  assert.deepEqual(read(response(), GlucoseUnit.MgDl, NOW - 6 * MINUTE).properties, {});
  assert.deepEqual(read(response({ current: null })).properties, {});
  assert.deepEqual(read(null).properties, {});
});

test('every short text has at most 7 characters, and no number is cut', () => {
  const amounts = [0, 0.05, 9.99, 12.345, 123.456, 1234.5, -0.004, -1.25, -12.345, -123.4];
  for (const n of amounts) {
    for (const direction of ['TripleUp', 'DoubleUp', 'SingleUp', 'FortyFiveUp', 'Flat', 'FortyFiveDown', 'SingleDown', 'DoubleDown', 'TripleDown']) {
      for (const status of ['UrgentLow', 'Low', 'InRange', 'High', 'UrgentHigh']) {
        const s = response({
          current: { sgv: 600, direction, delta: n * 10, mills: NOW, status },
          iob: n, cob: Math.abs(n) * 10, basal: { rate: Math.abs(n), holdsUntilMills: NOW + MINUTE }
        });
        for (const unit of Object.values(GlucoseUnit)) {
          for (const [name, text] of Object.entries(short(s, unit))) {
            assert.ok(text.length <= 7, `${name}: ${text}`);
          }
          const iob = short(s, unit).insulin_on_board;
          if (iob) assert.ok(Math.abs(parseFloat(iob) - n) <= 0.5, `${n} became ${iob}`);
        }
      }
    }
  }
  assert.equal(values.shortest(['12345678', '1234567']), '1234567');
  assert.equal(values.shortest(['12345678']), null);
});
