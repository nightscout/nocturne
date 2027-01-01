const test = require('node:test');
const assert = require('node:assert/strict');
const { Health, toRecords } = require('../src/pkjs/health');
const { NocturneClient, SCOPES } = require('../src/pkjs/nocturne');
const { NetworkError } = require('../src/pkjs/http');
const { SettingKey } = require('../src/pkjs/settings');
const { Key, HealthAccess, NO_STEPS } = require('../src/pkjs/wire');
const { memoryStore, scriptedServer, manualTimers, recordingOutbox, settle } = require('./fakes');

const SERVER = 'https://you.nocturne.run';
const MINUTE = 60;
const CHUNK = 120;
const NOW = Date.UTC(2026, 11, 10, 12, 0, 30) / 1000;
const THIS_MINUTE = NOW - 30;
const DAY = 24 * 60 * MINUTE;

const ok = { status: 200, json: [] };
const uploads = { 'POST /api/v4/stepcount': ok, 'POST /api/v4/heartrate': ok };

// A watch that has `steps(minute)` and `heart(minute)` for its last `days`, and answers as health.rs does.
function watch(options) {
  return {
    answer(from, now) {
      const finished = now - (now % MINUTE) - MINUTE;
      const end = Math.max(from, Math.min(finished, from + CHUNK * MINUTE));
      const times = [];
      for (let at = from; at < end; at += MINUTE) times.push(at);
      return {
        HealthAccess: HealthAccess.Allowed, HealthStart: from, HealthEnd: end,
        HealthSteps: times.map(options.steps), HealthHeart: times.map(options.heart || (() => 0))
      };
    }
  };
}

function setup(options = {}) {
  const session = {
    server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: (NOW + 30 * DAY) * 1000,
    scope: options.scope === undefined ? `${SCOPES} stepcount.readwrite heartrate.readwrite` : options.scope
  };
  const store = options.store || memoryStore({
    'nocturne.session': session,
    'clay-settings': { [SettingKey.SendHealth]: options.on !== false }
  });
  const server = scriptedServer(options.routes || uploads);
  const clock = { now: NOW, watch: 'watch-a' };
  const timers = manualTimers();
  const outbox = recordingOutbox();
  const now = () => clock.now * 1000;
  const health = new Health({
    client: new NocturneClient(server.request, store, now), outbox, store, now, watch: () => clock.watch,
    schedule: timers.schedule, cancel: timers.cancel
  });
  const asked = () => outbox.sent.map((m) => m[Key.HealthFrom]);
  return {
    health, store, server, clock, timers, outbox, asked,
    records: (path) => server.requests.filter((r) => r.route === `POST ${path}`).flatMap((r) => r.json),
    // Answers every question of a round.
    async play(device) {
      let answered = outbox.sent.length;
      health.round(SERVER);
      while (answered < outbox.sent.length) {
        assert.ok(answered < 500, 'the round does not end');
        const from = outbox.sent[answered++][Key.HealthFrom];
        health.received(device.answer(from, clock.now));
        await settle();
      }
      return answered;
    }
  };
}

// What the server holds: one record for each data source and identifier.
function stored(records) {
  return new Map(records.map((r) => [`${r.dataSource}|${r.syncIdentifier}`, r.metric ?? r.bpm]));
}

test('a minute becomes one record under its own time and identifier', () => {
  const at = THIS_MINUTE - 600;
  const { steps, heartRates } = toRecords(at, [12, 0, NO_STEPS, 3], [71, 0, 90, 0]);
  assert.deepEqual(steps.map((r) => [r.timestamp, r.metric, r.syncIdentifier, r.dataSource, r.source]), [
    [new Date(at * 1000).toISOString(), 12, `steps:${at / 60}`, 'pebble', 0],
    [new Date((at + 180) * 1000).toISOString(), 3, `steps:${at / 60 + 3}`, 'pebble', 0]
  ]);
  assert.deepEqual(heartRates.map((r) => [r.bpm, r.syncIdentifier]), [[71, `heart:${at / 60}`]]);
});

test('the data source is the one the server names', () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const source = fs.readFileSync(path.join(__dirname, '../../Core/Nocturne.Core.Constants/DataSources.cs'), 'utf8');
  assert.match(source, new RegExp(`const string Pebble = "${toRecords(0, [1], [0]).steps[0].dataSource}";`));
});

test('nothing is asked for while it is off, or before the person allowed it in Nocturne', () => {
  for (const options of [{ on: false }, { scope: SCOPES }, { scope: null }]) {
    const { health, outbox } = setup(options);
    health.round(SERVER);
    assert.deepEqual(outbox.sent, []);
  }
});

test('minutes that were not asked for, or arrive after it was turned off, are not uploaded', async () => {
  const device = watch({ steps: () => 10 });
  const unasked = setup();
  unasked.health.received(device.answer(THIS_MINUTE - 600, NOW));
  await settle();
  assert.deepEqual(unasked.server.requests, []);

  const off = setup();
  off.health.round(SERVER);
  off.store.set('clay-settings', { [SettingKey.SendHealth]: false });
  off.health.received(device.answer(off.asked()[0], NOW));
  await settle();
  assert.deepEqual(off.server.requests, []);
});

test('the first round sends the week the watch holds, each minute once, and none that still runs', async () => {
  const s = setup();
  await s.play(watch({ steps: () => 1 }));
  const sent = s.records('/api/v4/stepcount');
  const minutes = sent.map((r) => Number(r.syncIdentifier.split(':')[1]) * MINUTE);
  assert.equal(minutes[0], THIS_MINUTE - 7 * DAY);
  assert.equal(minutes.at(-1), THIS_MINUTE - 2 * MINUTE);
  assert.equal(new Set(minutes).size, minutes.length);
  assert.equal(minutes.length, 7 * 24 * 60 - 1);
  assert.equal(s.health.status(SERVER).sentTo, (THIS_MINUTE - MINUTE) * 1000);
});

test('the next round waits a quarter of an hour, then goes on from the stored minute', async () => {
  const s = setup();
  const device = watch({ steps: () => 1 });
  await s.play(device);
  const before = s.records('/api/v4/stepcount').length;
  s.clock.now += 5 * MINUTE;
  const asked = s.outbox.sent.length;
  s.health.round(SERVER);
  assert.equal(s.outbox.sent.length, asked);

  s.clock.now += 10 * MINUTE;
  s.health.round(SERVER);
  s.health.received(device.answer(s.asked().at(-1), s.clock.now));
  await settle();
  const all = s.records('/api/v4/stepcount');
  assert.equal(all.length, before + 15);
  assert.equal(stored(all).size, all.length);
});

test('a round after days away fills the gap', async () => {
  const s = setup();
  await s.play(watch({ steps: () => 1 }));
  s.clock.now += 2 * DAY;
  await s.play(watch({ steps: () => 1 }));
  assert.equal(stored(s.records('/api/v4/stepcount')).size, 9 * 24 * 60 - 1);
});

test('minutes sent again after a reinstall are the same records', async () => {
  const device = watch({ steps: (at) => (at / MINUTE) % 50, heart: (at) => 60 + (at / MINUTE) % 9 });
  const first = setup();
  await first.play(device);
  const second = setup();
  await second.play(device);
  for (const path of ['/api/v4/stepcount', '/api/v4/heartrate']) {
    const once = first.records(path);
    assert.deepEqual(stored([...once, ...second.records(path)]), stored(once));
  }
});

test('an upload that fails keeps its place, and the next reading tries it again', async () => {
  const s = setup({ routes: { 'POST /api/v4/stepcount': [new NetworkError('network'), ok], 'POST /api/v4/heartrate': ok } });
  const device = watch({ steps: () => 1 });
  s.health.round(SERVER);
  s.health.received(device.answer(s.asked()[0], NOW));
  await settle();
  assert.equal(s.health.status(SERVER).sentTo, 0);
  assert.match(s.health.status(SERVER).problem, /Cannot connect/);
  s.health.round(SERVER);
  assert.equal(s.asked()[1], s.asked()[0]);
});

test('a heart rate upload that fails after the steps keeps the place too', async () => {
  const s = setup({ routes: { 'POST /api/v4/stepcount': ok, 'POST /api/v4/heartrate': { status: 500, json: null } } });
  s.health.round(SERVER);
  s.health.received(watch({ steps: () => 1, heart: () => 60 }).answer(s.asked()[0], NOW));
  await settle();
  assert.equal(s.health.status(SERVER).sentTo, 0);
});

test('a watch that does not answer is asked again from the same minute', async () => {
  const s = setup();
  s.health.round(SERVER);
  s.health.round(SERVER);
  assert.equal(s.outbox.sent.length, 1, 'one question at a time');
  await s.timers.runAll();
  s.health.round(SERVER);
  assert.equal(s.asked()[1], s.asked()[0]);
});

test('an answer that comes twice is uploaded once', async () => {
  const s = setup();
  s.health.round(SERVER);
  const answer = watch({ steps: () => 1 }).answer(s.asked()[0], NOW);
  s.health.received(answer);
  s.health.received(answer);
  await settle();
  s.health.received(answer); // late, after the next question
  s.health.received(watch({ steps: () => 1 }).answer(s.asked()[1], NOW));
  await settle();
  assert.equal(s.records('/api/v4/stepcount').length, 2 * CHUNK);
});

test('a time the watch has no minutes for is passed, and a refusal is not', async () => {
  const gap = setup();
  gap.health.round(SERVER);
  const end = gap.asked()[0] + CHUNK * MINUTE;
  gap.health.received({ HealthAccess: HealthAccess.Allowed, HealthEnd: end });
  await settle();
  assert.equal(gap.asked()[1], end);

  for (const access of [HealthAccess.Refused, HealthAccess.Unsupported]) {
    const s = setup();
    s.health.round(SERVER);
    s.health.received({ HealthAccess: access });
    assert.equal(s.health.status(SERVER).sentTo, 0);
    assert.notEqual(s.health.status(SERVER).problem, '');
  }
});

test('a clock that is ahead does not hold the place in the future', async () => {
  const s = setup();
  s.health.round(SERVER);
  s.health.received({ HealthAccess: HealthAccess.Allowed, HealthEnd: NOW + DAY });
  await settle();
  assert.equal(s.health.status(SERVER).sentTo, 0);

  s.store.set('nocturne.health', { server: SERVER, next: { 'watch-a': NOW + DAY } });
  s.health.stop();
  s.health.round(SERVER);
  assert.ok(s.asked().at(-1) <= NOW);
});

test('another server starts with its own place', () => {
  const s = setup();
  s.store.set('nocturne.health', { server: 'https://other.nocturne.run', next: { 'watch-a': THIS_MINUTE - 600 } });
  s.health.round(SERVER);
  assert.equal(s.asked()[0], THIS_MINUTE - 7 * DAY);
});

test('a second watch has a place of its own', async () => {
  const s = setup();
  await s.play(watch({ steps: () => 1 }));
  s.clock.watch = 'watch-b';
  s.clock.now += 20 * MINUTE;
  s.health.round(SERVER);
  assert.equal(s.asked().at(-1), THIS_MINUTE + 20 * MINUTE - 7 * DAY);
  await s.timers.runAll();
  s.clock.watch = 'watch-a';
  s.health.round(SERVER);
  assert.equal(s.asked().at(-1), THIS_MINUTE - MINUTE);
});
