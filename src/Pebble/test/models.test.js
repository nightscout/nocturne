const test = require('node:test');
const assert = require('node:assert/strict');
require('./setup');
const { csharpEnum } = require('./source');
const models = require('../src/pkjs/models');
const { Trend, Band } = require('../src/pkjs/wire');

const MODELS = 'src/Core/Nocturne.Core.Models';

test('every Direction has an arrow', () => {
  assert.deepEqual(Object.keys(models.DirectionTrend), csharpEnum(`${MODELS}/Direction.cs`, 'Direction'));
});

test('every GlucoseStatus has a band', () => {
  assert.deepEqual(Object.keys(models.GlucoseStatusBand), csharpEnum(`${MODELS}/V4/GlucoseStatus.cs`, 'GlucoseStatus'));
});

test('GlucoseUnit mirrors the C# enum', () => {
  assert.deepEqual(Object.keys(models.GlucoseUnit), csharpEnum(`${MODELS}/V4/GlucoseUnit.cs`, 'GlucoseUnit'));
  for (const [name, value] of Object.entries(models.GlucoseUnit)) {
    assert.equal(value, name);
  }
});

test('an unknown direction or status draws nothing rather than failing', () => {
  assert.equal(models.trendOf('Sideways'), Trend.None);
  assert.equal(models.trendOf(undefined), Trend.None);
  assert.equal(models.trendOf('toString'), Trend.None);
  assert.equal(models.bandOf('Purple'), Band.Unknown);
  assert.equal(models.bandOf(null), Band.Unknown);
});

test('the status endpoint\'s units read as a GlucoseUnit', () => {
  assert.equal(models.parseGlucoseUnit('mmol'), models.GlucoseUnit.Mmol);
  assert.equal(models.parseGlucoseUnit('mmol/L'), models.GlucoseUnit.Mmol);
  assert.equal(models.parseGlucoseUnit('mg/dl'), models.GlucoseUnit.MgDl);
  assert.equal(models.parseGlucoseUnit(undefined), null);
  assert.equal(models.parseGlucoseUnit('stone'), null);
});
