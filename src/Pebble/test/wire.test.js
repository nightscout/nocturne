const test = require('node:test');
const assert = require('node:assert/strict');
require('./setup');
const { rustEnum, rustConst } = require('./source');
const wire = require('../src/pkjs/wire');

const STATE = 'src/Pebble/watch/core/src/state.rs';
const MESSAGE = 'src/Pebble/watch/core/src/message.rs';

for (const name of ['Trend', 'Band', 'Source', 'AlertLevel']) {
  test(`${name} mirrors core's ${name}`, () => {
    assert.deepEqual(Object.entries(wire[name]), rustEnum(STATE, name));
  });
}

test('the message keys are core\'s Key, numbered from 10000', () => {
  for (const [name, index] of rustEnum(MESSAGE, 'Key')) {
    assert.equal(wire.Key[name], 10000 + index, name);
  }
});

test('the graph has as many slots as the watch draws', () => {
  assert.equal(wire.GRAPH_SLOTS, rustConst(STATE, 'GRAPH_SLOTS'));
});
