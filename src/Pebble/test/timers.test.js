const test = require('node:test');
const assert = require('node:assert/strict');
const { Feeder, Phase } = require('../src/pkjs/feeder');
const { NocturneClient } = require('../src/pkjs/nocturne');
const Outbox = require('../src/pkjs/outbox');
const { memoryStore, scriptedServer, recordingOutbox, settle } = require('./fakes');

// The default timers with a browser's rule: Node's own accept any receiver.
function withBrowserTimers(t) {
  const calls = [];
  function strict(name, result) {
    return function (...args) {
      if (this !== undefined && this !== globalThis) {
        throw new TypeError('Illegal invocation');
      }
      calls.push([name, ...args]);
      return result;
    };
  }
  t.mock.method(globalThis, 'setTimeout', strict('set', 1));
  t.mock.method(globalThis, 'clearTimeout', strict('clear'));
  return calls;
}

test('the feeder signs in with a browser\'s timers', async (t) => {
  const calls = withBrowserTimers(t);
  const store = memoryStore();
  const server = scriptedServer({
    'POST /api/oauth/register': { status: 200, json: { client_id: 'c' } },
    'POST /api/oauth/device': {
      status: 200,
      json: { device_code: 'd', user_code: 'ABCD-EFGH', verification_uri: 'https://x.example/oauth/device', interval: 5, expires_in: 600 }
    }
  });
  const feeder = new Feeder({ watch: () => 'watch-a', client: new NocturneClient(server.request, store), outbox: recordingOutbox(), store });
  feeder.start();
  await feeder.signIn('x.example');
  await settle();
  assert.equal(feeder.phase(), Phase.SigningIn);
  assert.equal(feeder.signInStatus().code, 'ABCD-EFGH');
  assert.ok(calls.some(([name, , ms]) => name === 'set' && ms === 5000));
});

test('the outbox retries with a browser\'s timers', (t) => {
  const calls = withBrowserTimers(t);
  new Outbox((message, onSuccess, onFailure) => onFailure()).send({ 1: 1 });
  assert.equal(calls.length, 1);
});
