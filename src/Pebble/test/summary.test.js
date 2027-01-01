const test = require('node:test');
const assert = require('node:assert/strict');
const contract = require('../src/pkjs/contract.json');
const summary = require('../src/pkjs/summary');
const { Key, Trend, Band, Source, GRAPH_SLOTS } = require('../src/pkjs/wire');
const { GlucoseUnit } = require('../src/pkjs/models');

const NOW = Date.UTC(2026, 11, 10, 12, 0, 0);
const MINUTE = 60 * 1000;

function response(overrides) {
  return Object.assign({
    current: { sgv: 117, direction: 'FortyFiveUp', delta: 3.6, mills: NOW, status: 'InRange' },
    history: [
      { sgv: 110, mills: NOW - 10 * MINUTE },
      { sgv: 112, mills: NOW - 5 * MINUTE }
    ],
    iob: 1.234,
    iobKnown: true,
    cob: 12.4,
    cobKnown: true,
    thresholds: { urgentLow: 55, low: 70, high: 180, urgentHigh: 250 },
    staleAfterMills: 15 * MINUTE
  }, overrides);
}

test('a reading becomes the watch message, by key', () => {
  const message = summary.toWatchMessage(response(), GlucoseUnit.MgDl);
  assert.equal(message[Key.Source], Source.Nocturne);
  assert.equal(message[Key.ReadingTime], NOW / 1000);
  assert.equal(message[Key.ValueText], '117');
  assert.equal(message[Key.DeltaText], '+4');
  assert.equal(message[Key.Trend], Trend.FortyFiveUp);
  assert.equal(message[Key.Status], Band.InRange);
  assert.equal(message[Key.StaleAfter], 15 * 60);
  assert.equal(message[Key.GraphEnd], NOW / 1000);
  assert.equal(message[Key.RangeLow], 70);
  assert.equal(message[Key.RangeHigh], 180);
  assert.equal(message[Key.LoopText], 'IOB 1.23U  COB 12g');
});

test('each value has the type the contract gives its key', () => {
  const message = summary.toWatchMessage(response(), GlucoseUnit.MgDl);
  const typeOf = (value) => (Array.isArray(value) ? 'bytes' : typeof value === 'string' ? 'text' : 'uint');
  const sent = Object.values(contract.keys).filter((key) => key.id in message);
  assert.deepEqual(sent.map((key) => [key.id, key.type]), sent.map((key) => [key.id, typeOf(message[key.id])]));
  assert.equal(sent.length, Object.keys(message).length);
});

test('mmol/L shows one decimal place, and a zero delta has no minus sign', () => {
  const message = summary.toWatchMessage(
    response({ current: { sgv: 117, direction: 'Flat', delta: -0.4, mills: NOW, status: 'InRange' } }),
    GlucoseUnit.Mmol);
  assert.equal(message[Key.ValueText], '6.5');
  assert.equal(message[Key.DeltaText], '+0.0');
});

test('no current reading sends nothing', () => {
  assert.equal(summary.toWatchMessage(response({ current: null }), GlucoseUnit.MgDl), null);
  assert.equal(summary.toWatchMessage(null, GlucoseUnit.MgDl), null);
});

test('a reading an older server sends without a value is no reading', () => {
  const current = { sgv: 0, direction: 'Flat', mills: NOW, status: 'UrgentLow' };
  assert.equal(summary.toWatchMessage(response({ current }), GlucoseUnit.MgDl), null);

  const history = [{ sgv: 0, mills: NOW - 5 * MINUTE }];
  assert.deepEqual(summary.graphSlots(response({ history })).slice(-2), [0, 59]);
});

test('a server without the window or bounds falls back to the default and no band', () => {
  const message = summary.toWatchMessage(response({ staleAfterMills: undefined, thresholds: null }), GlucoseUnit.MgDl);
  assert.equal(message[Key.StaleAfter], 12 * 60);
  assert.equal(message[Key.RangeLow], 0);
  assert.equal(message[Key.RangeHigh], 0);
});

test('unknown loop data is left out', () => {
  assert.equal(summary.formatLoop({ iob: 2, iobKnown: false, cob: 0, cobKnown: true }), 'COB 0g');
  assert.equal(summary.formatLoop({ iobKnown: false, cobKnown: false }), '');
});

test('the graph puts each reading in its five-minute slot, newest last, halved', () => {
  const slots = summary.graphSlots(response());
  assert.equal(slots.length, GRAPH_SLOTS);
  assert.deepEqual(slots.slice(-3), [55, 56, 59]);
  assert.ok(slots.slice(0, -3).every((slot) => slot === 0));
});

// Prelude encodes the same graph, and tests against a copy of the same fixture.
test('the graph is the one of the shared fixture', () => {
  const fixture = require('./fixtures/graph.json');
  const at = (reading) => ({ sgv: reading.mgdl, mills: NOW - reading.secondsBefore * 1000 });
  const current = at(fixture.readings.find((reading) => reading.secondsBefore === 0));
  assert.deepEqual(summary.graphSlots(response({ current, history: fixture.readings.map(at) })), fixture.slots);
});

test('graph values stay within a byte and above the no-reading mark', () => {
  const slots = summary.graphSlots(response({
    current: { sgv: 700, mills: NOW },
    history: [{ sgv: 1, mills: NOW - 5 * MINUTE }, { sgv: 120, mills: NOW + MINUTE }]
  }));
  assert.deepEqual(slots.slice(-2), [1, 255]);
});

test('the next read is due just after the next reading, within bounds', () => {
  const fresh = response({ current: { sgv: 100, mills: NOW - MINUTE } });
  assert.equal(summary.nextPollDelay(fresh, NOW), 4.5 * MINUTE);
  const late = response({ current: { sgv: 100, mills: NOW - 20 * MINUTE } });
  assert.equal(summary.nextPollDelay(late, NOW), MINUTE);
  assert.equal(summary.nextPollDelay(null, NOW), MINUTE);
});

test('a reading past the range of the sensor is the word, with no flat arrow', () => {
  const past = (outsideSensorRange, direction) => summary.toWatchMessage(
    response({ current: { sgv: 401, mills: NOW, direction, outsideSensorRange } }), GlucoseUnit.MgDl);

  assert.equal(past('Above', 'Flat')[Key.ValueText], 'HIGH');
  assert.equal(past('Below', 'Flat')[Key.ValueText], 'LOW');
  assert.equal(past('Above', 'Flat')[Key.Trend], Trend.None);
  assert.equal(past('Above', 'SingleUp')[Key.Trend], Trend.SingleUp);
  assert.equal(past(undefined, 'Flat')[Key.ValueText], '401');
  assert.equal(past(undefined, 'Flat')[Key.Trend], Trend.Flat);
});
