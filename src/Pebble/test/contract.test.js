// package.json and the README repeat parts of contract.json: the SDK reads the one and people the
// other.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const contract = require('../src/pkjs/contract.json');
const wire = require('../src/pkjs/wire');

const keys = Object.entries(contract.keys);

test('package.json declares the keys of the contract', () => {
  assert.deepEqual(require('../package.json').pebble.messageKeys, { ...wire.Key });
});

test('a key has a number of its own', () => {
  assert.equal(new Set(keys.map(([, key]) => key.id)).size, keys.length);
});

test('the README table lists each key with its number and direction', () => {
  const readme = fs.readFileSync(path.join(__dirname, '..', 'README.md'), 'utf8');
  const direction = { watch: 'phone > watch', phone: 'watch > phone', settings: 'settings only' };
  const rows = [...readme.matchAll(/^\| (1\d{4}) \| (\w+) +\| ([^|]+?) +\|/gm)].map((m) => m.slice(1));
  assert.deepEqual(rows, keys.map(([name, key]) => [String(key.id), name, direction[key.to]]));
});
