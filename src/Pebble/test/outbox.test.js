const test = require('node:test');
const assert = require('node:assert/strict');
const Outbox = require('../src/pkjs/outbox');

function phone() {
  const calls = [];
  return {
    calls,
    send: (message, onSuccess, onFailure) => calls.push({ message, onSuccess, onFailure })
  };
}

test('one message is in flight; what waits is merged, newest keys winning', () => {
  const p = phone();
  const outbox = new Outbox(p.send, () => {});
  outbox.send({ 1: 'a' });
  outbox.send({ 2: 'b' });
  outbox.send({ 2: 'c', 3: 'd' });
  assert.equal(p.calls.length, 1);
  p.calls[0].onSuccess();
  assert.deepEqual(p.calls[1].message, { 2: 'c', 3: 'd' });
});

test('replace drops what waits and the retry of a failed send', () => {
  const p = phone();
  let retry = null;
  const outbox = new Outbox(p.send, (callback) => { retry = callback; });
  outbox.send({ 1: 'old reading' });
  outbox.send({ 2: 'old notice' });
  outbox.replace({ 9: 'forget' });
  p.calls[0].onFailure();
  assert.equal(retry, null, 'the failed old reading is not retried');
  assert.deepEqual(p.calls[1].message, { 9: 'forget' });
  outbox.send({ 1: 'new reading' });
  p.calls[1].onSuccess();
  assert.deepEqual(p.calls[2].message, { 1: 'new reading' });
});

test('replace starts its own retries', () => {
  const p = phone();
  let retry = null;
  const outbox = new Outbox(p.send, (callback) => { retry = callback; });
  outbox.send({ 1: 'old reading' });
  p.calls[0].onFailure();
  retry();
  p.calls[1].onFailure();
  retry();
  p.calls[2].onFailure(); // the old reading is now waiting out its last backoff
  outbox.replace({ 9: 'forget' });
  retry();
  assert.deepEqual(p.calls[3].message, { 9: 'forget' });
  p.calls[3].onFailure();
  retry();
  assert.deepEqual(p.calls[4] && p.calls[4].message, { 9: 'forget' }, 'the forget is retried, not dropped');
});

test('replace keeps what is sent after it', () => {
  const p = phone();
  const outbox = new Outbox(p.send, () => {});
  outbox.send({ 1: 'a' });
  outbox.replace({ 9: 'forget' });
  outbox.send({ 1: 'new reading' });
  p.calls[0].onSuccess();
  assert.deepEqual(p.calls[1].message, { 9: 'forget', 1: 'new reading' });
});

test('a failed send retries with backoff, under newer values', () => {
  const p = phone();
  const delays = [];
  let retry = null;
  const outbox = new Outbox(p.send, (callback, ms) => { delays.push(ms); retry = callback; });
  outbox.send({ 1: 'a', 2: 'b' });
  p.calls[0].onFailure();
  outbox.send({ 2: 'newer' });
  retry();
  assert.deepEqual(p.calls[1].message, { 1: 'a', 2: 'newer' });
  p.calls[1].onFailure();
  assert.deepEqual(delays, [1000, 2000]);
});

test('after the last retry the message is dropped and the next one goes', () => {
  const p = phone();
  let retry = null;
  const outbox = new Outbox(p.send, (callback) => { retry = callback; });
  outbox.send({ 1: 'a' });
  for (let i = 0; i < 3; i++) {
    p.calls[i].onFailure();
    retry();
  }
  p.calls[3].onFailure();
  assert.equal(p.calls.length, 4);
  outbox.send({ 2: 'b' });
  assert.deepEqual(p.calls[4].message, { 2: 'b' });
});

test('a message that is given up is reported', () => {
  const waiting = [];
  const outbox = new Outbox((message, onSuccess, onFailure) => onFailure(), (callback) => waiting.push(callback));
  let dropped = 0;
  outbox.onDropped = () => { dropped++; };
  outbox.send({ 1: 'a' });
  while (waiting.length) waiting.shift()();
  assert.equal(dropped, 1);
});
