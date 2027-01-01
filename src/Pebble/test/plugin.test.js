const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const bundle = require('../src/plugin/bundle');
const Source = require('../src/plugin/source');
const { NocturneClient, SCOPES } = require('../src/pkjs/nocturne');
const { NetworkError } = require('../src/pkjs/http');
const { SettingKey, UnitsSetting } = require('../src/pkjs/settings');
const { memoryStore, scriptedServer } = require('./fakes');
const manifest = require('../package.json').pebble.plugin;

const SERVER = 'https://you.nocturne.run';
const NOW = Date.UTC(2026, 11, 10, 12, 0, 0);
const MINUTE = 60 * 1000;
const session = { server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 3_600_000, scope: SCOPES };

const summary = (overrides) => ({
  status: 200,
  json: Object.assign({
    current: { sgv: 117, direction: 'Flat', delta: 0, mills: NOW - MINUTE, status: 'InRange' }, history: [],
    iobKnown: false, cobKnown: false, staleAfterMills: 12 * MINUTE, serverMills: NOW
  }, overrides)
});

function setup(answers, options = {}) {
  const store = memoryStore({
    'nocturne.session': options.session === undefined ? session : options.session,
    'clay-settings': { [SettingKey.ServerUrl]: 'you.nocturne.run', [SettingKey.Units]: UnitsSetting.MgDl, [SettingKey.ShareValues]: true }
  });
  const clock = { now: NOW };
  const server = scriptedServer({ 'GET /api/v4/summary': answers, ...options.routes });
  const now = () => clock.now;
  return { clock, store, server, source: new Source({ client: new NocturneClient(server.request, store, now), store, now }) };
}
const shown = (answer) => answer.instances[0].properties;

test('a value is good until the reading is stale, counted from the reading', async () => {
  const s = setup(summary());
  const answer = await s.source.answer();
  assert.equal(shown(answer).glucose.shortText.text, '117');
  assert.equal(answer.validUntilMs, NOW - MINUTE + 12 * MINUTE);
});

test('a phone clock that is wrong moves the end with it', async () => {
  const s = setup(summary({ serverMills: NOW + 10 * MINUTE, current: { sgv: 117, mills: NOW + 9 * MINUTE, status: 'InRange' } }));
  const answer = await s.source.answer();
  assert.equal(answer.validUntilMs, NOW - MINUTE + 12 * MINUTE);
  const old = setup(summary({ serverMills: NOW + 10 * MINUTE, current: { sgv: 117, mills: NOW - 3 * MINUTE, status: 'InRange' } }));
  assert.equal(shown(await old.source.answer()).glucose, undefined, '13 minutes old by the clock of the server');
});

test('a failed read gives the last reading only while it is fresh, and then clears it', async () => {
  const s = setup([summary(), new NetworkError('network')]);
  await s.source.answer();
  s.clock.now += 5 * MINUTE;
  const held = await s.source.answer();
  assert.equal(shown(held).glucose.shortText.text, '117');
  assert.equal(held.validUntilMs, NOW + 11 * MINUTE, 'the failed read makes it no younger');
  s.clock.now = NOW + 11 * MINUTE;
  const cleared = await s.source.answer();
  assert.deepEqual(Object.keys(shown(cleared)), ['name', 'reading_time']);
  assert.equal(cleared.instances.length, 1, 'a face that skips an empty list would keep the old value');
});

test('signed out, or refused by the server, there are no values and none are kept', async () => {
  const s = setup([summary()]);
  await s.source.answer();
  s.store.set('nocturne.session', { server: SERVER, clientId: 'c' });
  assert.deepEqual(Object.keys(shown(await s.source.answer())), ['name']);
  assert.equal(s.store.get('nocturne.plugin'), null);

  const refused = setup({ status: 401, json: null }, { routes: { 'POST /api/oauth/token': { status: 400, json: { error: 'invalid_grant' } } } });
  assert.deepEqual(Object.keys(shown(await refused.source.answer())), ['name']);
});

test('an answer that comes after the sign-out is neither given nor kept', async () => {
  const s = setup(summary());
  const reading = s.source.answer();
  s.store.set('nocturne.session', { server: SERVER, clientId: 'c' });
  assert.deepEqual(Object.keys(shown(await reading)), ['name']);
  assert.equal(s.store.get('nocturne.plugin'), null);

  const failed = setup([summary(), new NetworkError('network')]);
  await failed.source.answer();
  failed.clock.now += MINUTE;
  const last = failed.source.answer();
  failed.store.set('nocturne.session', { server: SERVER, clientId: 'c' });
  assert.deepEqual(Object.keys(shown(await last)), ['name']);
});

test('nothing is read or given until the person shares the values, and nothing is kept after', async () => {
  const s = setup([summary()]);
  await s.source.answer();
  s.store.set('clay-settings', { [SettingKey.ServerUrl]: 'you.nocturne.run', [SettingKey.Units]: UnitsSetting.MgDl });
  assert.deepEqual(Object.keys(shown(await s.source.answer())), ['name']);
  assert.equal(s.store.get('nocturne.plugin'), null);
  const never = setup([summary()]);
  never.store.set('clay-settings', { [SettingKey.ServerUrl]: 'you.nocturne.run', [SettingKey.Units]: UnitsSetting.MgDl });
  await never.source.answer();
  assert.equal(never.server.requests.length, 0);
});

test('another server never gets the values of the last one', async () => {
  const s = setup([summary(), new NetworkError('network')]);
  await s.source.answer();
  const other = 'https://other.nocturne.run';
  s.store.set('clay-settings', { [SettingKey.ServerUrl]: other, [SettingKey.Units]: UnitsSetting.MgDl, [SettingKey.ShareValues]: true });
  s.store.set('nocturne.session', { ...session, server: other });
  assert.deepEqual(Object.keys(shown(await s.source.answer())), ['name']);
});

test('readers at the same time share one request', async () => {
  const s = setup(summary());
  await s.source.answer();
  await s.source.answer();
  assert.equal(s.server.requests.length, 1);
});

test('a token that the watchface has just replaced does not sign the person out', async () => {
  const s = setup(summary(), { session: { ...session, expiresAt: 0 } });
  const request = s.source._deps.client._request;
  s.source._deps.client._request = (options) => {
    if (!options.url.endsWith('/api/oauth/token')) return request(options);
    s.store.set('nocturne.session', { ...session, accessToken: 'at-2', refreshToken: 'rt-2' });
    return Promise.resolve({ status: 400, json: { error: 'invalid_grant' } });
  };
  assert.equal(shown(await s.source.answer()).glucose.shortText.text, '117');
  assert.equal(s.store.get('nocturne.session').refreshToken, 'rt-2');
  assert.equal(s.server.requests[0].headers.Authorization, 'Bearer at-2');
});

test('another app is always asked about before it reads the values', () => {
  const [permission] = manifest.definesPermissions;
  // The Pebble app gives a `read` permission without a question to an app with no network access.
  assert.equal(permission.kind, 'write');
  for (const source of manifest.sources) {
    assert.deepEqual(source.callerPermissions, [permission.name]);
  }
});

// The Pebble app gives a plugin `fetch`, `localStorage`, `console` and `Pebble`, and no timers.
function runBundle(answer) {
  const stored = new Map();
  let handler;
  const sandbox = {
    Pebble: { registerSourceHandler: (given) => { handler = given; } },
    console: { log() {} },
    localStorage: {
      getItem: (key) => (stored.has(key) ? stored.get(key) : null),
      setItem: (key, value) => stored.set(key, String(value)),
      removeItem: (key) => stored.delete(key)
    },
    fetch: (url, options) => answer(url, options)
  };
  vm.runInNewContext(bundle(), sandbox);
  return {
    stored,
    ask: () => new Promise((resolve, reject) => {
      Promise.resolve(handler({ category: 'glucose', item: 'reading' }, { data: resolve, error: reject })).catch(reject);
    })
  };
}

test('the built file answers with only what a plugin has', async () => {
  const now = Date.now();
  const json = { ...summary().json, current: { sgv: 117, mills: now, status: 'InRange', direction: 'Flat' }, serverMills: now };
  const asked = [];
  const plugin = runBundle((url, options) => {
    asked.push([url, options.headers.Authorization]);
    return Promise.resolve({ status: 200, text: () => Promise.resolve(JSON.stringify(json)) });
  });
  plugin.stored.set('nocturne.session', JSON.stringify({ ...session, expiresAt: now + 3_600_000 }));
  plugin.stored.set('clay-settings', JSON.stringify({ [SettingKey.ServerUrl]: 'you.nocturne.run', [SettingKey.Units]: UnitsSetting.MgDl, [SettingKey.ShareValues]: true }));
  const answer = await plugin.ask();
  assert.equal(shown(answer).glucose.shortText.text, '117');
  assert.deepEqual(asked, [[`${SERVER}/api/v4/summary?hours=3`, 'Bearer at']]);
  assert.doesNotMatch(JSON.stringify(answer), /at-|"at"|"rt"/);
});

test('the built file is what the manifest names, and holds no script of the watchface', () => {
  assert.equal(manifest.script, 'plugin.js');
  assert.doesNotMatch(bundle(), /sendAppMessage|src\/pkjs\/feeder/);
});
