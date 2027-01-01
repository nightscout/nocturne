const test = require('node:test');
const assert = require('node:assert/strict');
const { Feeder, Phase, Notice, displayUrl } = require('../src/pkjs/feeder');
const { NocturneClient, Feature, SCOPES } = require('../src/pkjs/nocturne');
const { NetworkError } = require('../src/pkjs/http');
const { SettingKey, UnitsSetting } = require('../src/pkjs/settings');
const { GlucoseUnit } = require('../src/pkjs/models');
const { Key, Source } = require('../src/pkjs/wire');
const { memoryStore, scriptedServer, manualTimers, recordingOutbox, settle } = require('./fakes');

const SERVER = 'https://you.nocturne.run';
const NOW = Date.UTC(2026, 11, 10, 12, 0, 0);

const routes = {
  'POST /api/oauth/register': { status: 200, json: { client_id: 'client-1' } },
  'POST /api/oauth/device': {
    status: 200,
    json: { device_code: 'dev-1', user_code: 'ABCD-EFGH', verification_uri: `${SERVER}/oauth/device`, interval: 5, expires_in: 600 }
  },
  'POST /api/oauth/token': [
    { status: 400, json: { error: 'authorization_pending' } },
    { status: 200, json: { access_token: 'at', refresh_token: 'rt', expires_in: 3600 } }
  ],
  'GET /api/v1/status': { status: 200, json: { settings: { units: 'mmol' } } },
  'GET /api/v4/summary': {
    status: 200,
    json: { current: { sgv: 117, direction: 'Flat', delta: 0, mills: NOW - 60 * 1000, status: 'InRange' }, history: [] }
  }
};

function setup(options) {
  const store = memoryStore(Object.assign({}, options.store, options.settings ? { 'clay-settings': options.settings } : {}));
  const server = scriptedServer(options.routes || routes);
  const timers = manualTimers();
  const outbox = recordingOutbox();
  const send = outbox.send;
  // What the watch may expect of the alerts goes apart from the rest: [AlertsFor, ...].
  const expected = [];
  outbox.send = function (message) {
    if (message[Key.AlertsFor] !== undefined && message[Key.Notice] === undefined) {
      expected.push(message[Key.AlertsFor]);
    } else {
      send.call(outbox, message);
    }
  };
  const feeder = new Feeder({
    client: new NocturneClient(server.request, store, () => NOW),
    outbox,
    store,
    watch: () => 'watch-a',
    schedule: timers.schedule,
    cancel: timers.cancel,
    now: () => NOW
  });
  return { feeder, server, timers, outbox, store, expected };
}

const configured = { [SettingKey.ServerUrl]: 'you.nocturne.run', [SettingKey.Units]: UnitsSetting.Server };

test('with no server set, the watch is told where to set one', () => {
  const { feeder, outbox } = setup({});
  feeder.start();
  assert.equal(feeder.phase(), Phase.NoServer);
  assert.deepEqual(outbox.sent, [{ [Key.Notice]: Notice.NoServer }]);
});

test('signing in shows the code on the watch, then the reading replaces it', async () => {
  const { feeder, outbox, timers } = setup({ settings: configured });
  feeder.start();
  await settle();
  assert.equal(feeder.phase(), Phase.SigningIn);
  assert.deepEqual(outbox.sent[0], { [Key.AuthCode]: 'ABCD-EFGH', [Key.AuthUrl]: 'you.nocturne.run/oauth/device' });
  assert.deepEqual(timers.delays(), [5000]);

  await timers.runAll(); // pending
  await timers.runAll(); // approved
  assert.equal(feeder.phase(), Phase.Reading);
  assert.ok(outbox.sent.some((m) => m[Key.AuthCode] === '' && m[Key.AuthUrl] === ''));
  const reading = outbox.sent[outbox.sent.length - 1];
  assert.equal(reading[Key.ValueText], '6.5');
  assert.equal(reading[Key.Notice], Notice.None);
  assert.deepEqual(timers.delays(), [4.5 * 60 * 1000]);
});

test('a refused sign-in stops until the settings are saved again', async () => {
  const { feeder, outbox, timers } = setup({
    settings: configured,
    routes: Object.assign({}, routes, { 'POST /api/oauth/token': { status: 400, json: { error: 'access_denied' } } })
  });
  feeder.start();
  await settle();
  await timers.runAll();
  assert.equal(feeder.phase(), Phase.Refused);
  assert.deepEqual(outbox.sent[outbox.sent.length - 1], { [Key.Notice]: Notice.SignInRefused });
  assert.deepEqual(timers.delays(), []);
});

test('a watch that asks again during sign-in gets the code again', async () => {
  const { feeder, outbox } = setup({ settings: configured });
  feeder.start();
  await settle();
  const before = outbox.sent.length;
  feeder.refresh();
  assert.deepEqual(outbox.sent[before], { [Key.AuthCode]: 'ABCD-EFGH', [Key.AuthUrl]: 'you.nocturne.run/oauth/device' });
});

test('an unreachable server is reported and read again later', async () => {
  const { feeder, outbox, timers } = setup({
    settings: Object.assign({}, configured, { [SettingKey.Units]: UnitsSetting.MgDl }),
    store: { 'nocturne.session': { server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 3_600_000 } },
    routes: { 'GET /api/v4/summary': new NetworkError('network') }
  });
  feeder.start();
  await settle();
  assert.deepEqual(outbox.sent, [{ [Key.Notice]: Notice.Unreachable }]);
  assert.deepEqual(timers.delays(), [60 * 1000]);
});

test('saving with sign-out revokes the session and starts a new sign-in', async () => {
  const { feeder, server, store } = setup({
    settings: Object.assign({}, configured, { [SettingKey.SignOut]: true }),
    store: { 'nocturne.session': { server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 1 } }
  });
  await feeder.settingsSaved(SERVER);
  await settle();
  assert.ok(server.requests.some((r) => r.route === 'POST /api/oauth/revoke'));
  assert.equal(store.get('clay-settings')[SettingKey.SignOut], false);
  assert.equal(feeder.phase(), Phase.SigningIn);
});

const signedIn = { 'nocturne.session': { server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 3_600_000 } };

test('a refresh while a read is under way starts no second read', async () => {
  const { feeder, server } = setup({ settings: configured, store: signedIn });
  feeder.start();
  feeder.refresh();
  await settle();
  assert.equal(server.requests.filter((r) => r.route === 'GET /api/v4/summary').length, 1);
  feeder.refresh();
  await settle();
  assert.equal(server.requests.filter((r) => r.route === 'GET /api/v4/summary').length, 2);
});

test('a refresh between a settings save and the restart asks the server for nothing', async () => {
  const saves = [
    [{}, SERVER],
    [{ [SettingKey.SignOut]: true }, SERVER],
    [{}, 'https://old.nocturne.run']
  ];
  for (const [change, previousServer] of saves) {
    const requests = async (refreshes) => {
      const { feeder, server } = setup({ settings: Object.assign({}, configured, change), store: signedIn });
      feeder.start();
      await settle();
      const before = server.requests.length;
      const saved = feeder.settingsSaved(previousServer);
      if (refreshes) feeder.refresh();
      await saved;
      await settle();
      return server.requests.slice(before).map((r) => r.route);
    };
    assert.deepEqual(await requests(true), await requests(false));
  }
});

test('a refresh between a sign-out and the restart does not show the old sign-in code', async () => {
  const { feeder, outbox, store } = setup({ settings: configured });
  feeder.start();
  await settle();
  store.set('clay-settings', Object.assign({}, configured, { [SettingKey.ServerUrl]: 'other.nocturne.run' }));
  const before = outbox.sent.length;
  const saved = feeder.settingsSaved(SERVER);
  feeder.refresh();
  assert.deepEqual(outbox.sent.slice(before), [{ [Key.Forget]: Source.Nocturne }]);
  await saved;
});

test('an answer without units shows no reading in a guessed unit', async () => {
  const { feeder, outbox, timers, store } = setup({
    settings: configured,
    store: signedIn,
    routes: Object.assign({}, routes, { 'GET /api/v1/status': [{ status: 200, json: null }, { status: 200, json: { settings: { units: 'mmol' } } }] })
  });
  feeder.start();
  await settle();
  assert.deepEqual(outbox.sent, [{ [Key.Notice]: Notice.Unreachable }]);
  assert.equal(store.get('nocturne.units'), null);

  await timers.runAll();
  assert.equal(outbox.sent[1][Key.ValueText], '6.5');
});

test('an answer without units keeps the unit read before', async () => {
  const { feeder, outbox } = setup({
    settings: configured,
    store: Object.assign({ 'nocturne.units': { server: SERVER, unit: GlucoseUnit.Mmol, at: 0 } }, signedIn),
    routes: Object.assign({}, routes, { 'GET /api/v1/status': { status: 200, json: null } })
  });
  feeder.start();
  await settle();
  assert.equal(outbox.sent[0][Key.ValueText], '6.5');
});

test('every reading repeats the clear of the sign-in code', async () => {
  const { feeder, outbox } = setup({ settings: configured, store: signedIn });
  feeder.start();
  await settle();
  assert.equal(outbox.sent[outbox.sent.length - 1][Key.AuthCode], '');
});

test('a read of the old server that finishes after a server change is not sent', async () => {
  const { feeder, outbox, store } = setup({ settings: configured, store: signedIn });
  let answerRead;
  let answerSignOut;
  feeder._client.summary = () => new Promise((resolve) => { answerRead = resolve; });
  feeder._client.signOut = () => new Promise((resolve) => { answerSignOut = resolve; });
  feeder.start();
  await settle();

  store.set('clay-settings', Object.assign({}, configured, { [SettingKey.ServerUrl]: 'other.nocturne.run' }));
  const saved = feeder.settingsSaved(SERVER);
  answerRead(routes['GET /api/v4/summary'].json); // the old server answers while the sign-out is slow
  await settle();
  answerSignOut();
  await saved;

  const forgetAt = outbox.sent.findIndex((m) => m[Key.Forget] === Source.Nocturne);
  assert.ok(forgetAt >= 0);
  assert.equal(outbox.sent.slice(forgetAt).filter((m) => m[Key.ValueText] === '6.5').length, 0);
});

test('a new server or a sign-out makes the watch forget the server reading', async () => {
  const forgets = (outbox) => outbox.sent.filter((m) => m[Key.Forget] === Source.Nocturne).length;

  const moved = setup({ settings: configured, store: signedIn });
  await moved.feeder.settingsSaved('https://old.nocturne.run');
  assert.equal(forgets(moved.outbox), 1);

  const same = setup({ settings: configured, store: signedIn });
  await same.feeder.settingsSaved(SERVER);
  assert.equal(forgets(same.outbox), 0, 'saving the same server keeps the reading');

  const signedOut = setup({ settings: Object.assign({}, configured, { [SettingKey.SignOut]: true }), store: signedIn });
  await signedOut.feeder.settingsSaved(SERVER);
  assert.equal(forgets(signedOut.outbox), 1);
});

test('the sign-in address drops its scheme to fit the watch', () => {
  assert.equal(displayUrl('https://you.nocturne.run/oauth/device'), 'you.nocturne.run/oauth/device');
});

const withLink = Object.assign({}, routes, {
  'POST /api/oauth/device': {
    status: 200,
    json: Object.assign({}, routes['POST /api/oauth/device'].json, {
      verification_uri_complete: `${SERVER}/oauth/device?user_code=ABCD-EFGH`
    })
  }
});

test('signing in from the settings page saves the server and gives the page a link', async () => {
  const { feeder, store, timers } = setup({ routes: withLink });
  feeder.start();
  feeder.signIn(' you.nocturne.run ');
  assert.equal(feeder.signInStatus().phase, Phase.SigningIn);
  assert.equal(feeder.signInStatus().link, '', 'no link before the server answers');
  await settle();
  assert.equal(store.get('clay-settings')[SettingKey.ServerUrl], 'you.nocturne.run');
  assert.deepEqual(feeder.signInStatus(), {
    phase: Phase.SigningIn,
    server: 'you.nocturne.run',
    code: 'ABCD-EFGH',
    link: `${SERVER}/oauth/device?user_code=ABCD-EFGH`,
    address: 'you.nocturne.run/oauth/device',
    problem: Notice.None,
    mayNeedPermission: false,
    allowed: [],
    allowing: false,
    allowRefused: false,
    health: { problem: '', sentTo: 0 }
  });

  await timers.runAll(); // pending
  await timers.runAll(); // approved
  assert.equal(feeder.signInStatus().phase, Phase.Reading);
  assert.equal(feeder.signInStatus().link, '');
});

test('saving or tapping again while a sign-in waits keeps its code', async () => {
  const { feeder, server } = setup({ routes: withLink });
  await feeder.signIn('you.nocturne.run');
  await settle();
  await feeder.signIn('you.nocturne.run/');
  await feeder.settingsSaved(SERVER);
  await settle();
  assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/device').length, 1);
  assert.equal(feeder.signInStatus().code, 'ABCD-EFGH');
});

test('a sign-in to another server never reads as signed in while the old one signs out', async () => {
  const { feeder, outbox } = setup({ settings: configured, store: signedIn, routes: withLink });
  feeder.start();
  await settle();
  assert.equal(feeder.signInStatus().phase, Phase.Reading);
  let answerSignOut;
  feeder._client.signOut = () => new Promise((resolve) => { answerSignOut = resolve; });
  const done = feeder.signIn('other.nocturne.run');
  await settle();
  assert.equal(feeder.signInStatus().phase, Phase.SigningIn);
  assert.equal(feeder.signInStatus().server, 'other.nocturne.run');
  assert.ok(outbox.sent.some((m) => m[Key.Forget] === Source.Nocturne));
  answerSignOut();
  await done;
});

test('signing in again to the server already signed in to keeps the session', async () => {
  const { feeder, server } = setup({ settings: configured, store: signedIn });
  feeder.start();
  await settle();
  await feeder.signIn('you.nocturne.run');
  await settle();
  assert.equal(feeder.signInStatus().phase, Phase.Reading);
  assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/device').length, 0);
});

test('a server that cannot be reached is a problem on the page, and a tap tries again', async () => {
  const { feeder } = setup({
    routes: Object.assign({}, withLink, {
      'POST /api/oauth/register': [new NetworkError('network'), routes['POST /api/oauth/register']]
    })
  });
  await feeder.signIn('you.nocturne.run');
  await settle();
  assert.equal(feeder.signInStatus().problem, Notice.Unreachable);
  await feeder.signIn('you.nocturne.run');
  await settle();
  assert.equal(feeder.signInStatus().problem, Notice.None);
  assert.equal(feeder.signInStatus().code, 'ABCD-EFGH');
});

test('an open settings page has a failed sign-in tried again without the minute wait', async () => {
  const { feeder, server, timers } = setup({
    routes: Object.assign({}, withLink, {
      'POST /api/oauth/register': [new NetworkError('network'), routes['POST /api/oauth/register']]
    })
  });
  let now = NOW;
  feeder._now = () => now;
  await feeder.signIn('you.nocturne.run');
  await settle();
  assert.equal(feeder.signInStatus().mayNeedPermission, true);
  feeder.retrySignIn();
  await settle();
  assert.equal(server.requests.length, 1, 'not at once');
  now += 4000;
  feeder.retrySignIn();
  feeder.retrySignIn();
  await settle();
  assert.equal(feeder.signInStatus().code, 'ABCD-EFGH');
  assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/device').length, 1);
  assert.deepEqual(timers.delays(), [5000], 'only the approval wait is left');
});

test("a server's text cannot end the page's script or act as a replace pattern", async () => {
  const hostile = {
    device_code: 'd', user_code: "</script>$'", interval: 5, expires_in: 600,
    verification_uri: 'javascript:alert(1)', verification_uri_complete: "https://x/?a=</script>$&"
  };
  const { feeder } = setup({
    routes: Object.assign({}, routes, { 'POST /api/oauth/device': { status: 200, json: hostile } })
  });
  await feeder.signIn('you.nocturne.run');
  await settle();
  assert.doesNotMatch(JSON.stringify(feeder.signInStatus()), /[<$]/);
  hostile.verification_uri_complete = 'javascript:alert(1)';
  const other = setup({ routes: Object.assign({}, routes, { 'POST /api/oauth/device': { status: 200, json: hostile } }) });
  await other.feeder.signIn('you.nocturne.run');
  await settle();
  assert.equal(other.feeder.signInStatus().link, '');
});

const approvedMore = (answers) => Object.assign({}, withLink, {
  'POST /api/oauth/token': answers || [
    { status: 400, json: { error: 'authorization_pending' } },
    { status: 200, json: { access_token: 'at-2', refresh_token: 'rt-2', expires_in: 3600, scope: `${SCOPES} stepcount.readwrite heartrate.readwrite` } }
  ]
});

test('allowing more keeps the sign-in and the reading, and then uses the new token', async () => {
  const { feeder, server, store, outbox, timers } = setup({ settings: configured, store: signedIn, routes: approvedMore() });
  feeder.start();
  await settle();
  const shown = outbox.sent.length;
  await feeder.signIn('you.nocturne.run', [Feature.Health]);
  await settle();

  assert.deepEqual(feeder.signInStatus().allowed, []);
  assert.equal(feeder.signInStatus().phase, Phase.Reading);
  assert.equal(feeder.signInStatus().allowing, true);
  assert.equal(feeder.signInStatus().code, 'ABCD-EFGH');
  assert.equal(server.requests.find((r) => r.route === 'POST /api/oauth/device').form.scope, `${SCOPES} stepcount.readwrite heartrate.readwrite`);
  assert.equal(outbox.sent.length, shown, 'the watch keeps the glucose and gets no code');
  assert.equal(store.get('nocturne.session').accessToken, 'at');
  feeder.refresh();
  await settle();
  assert.equal(server.requests.at(-1).headers.Authorization, 'Bearer at');

  await timers.runAll(); // pending
  await timers.runAll(); // approved
  assert.deepEqual(feeder.signInStatus().allowed, [Feature.Health]);
  assert.equal(feeder.signInStatus().allowing, false);
  feeder.refresh();
  await settle();
  assert.equal(server.requests.at(-1).headers.Authorization, 'Bearer at-2');
  assert.equal(outbox.sent.filter((m) => m[Key.Forget]).length, 0);
});

test('a refusal to allow more, or an expired code, ends the question and keeps the sign-in', async () => {
  for (const [error, refused] of [['access_denied', true], ['expired_token', false]]) {
    const { feeder, server, timers, store } = setup({
      settings: configured, store: signedIn, routes: approvedMore({ status: 400, json: { error } })
    });
    feeder.start();
    await settle();
    await feeder.signIn('you.nocturne.run', [Feature.Health]);
    await settle();
    await timers.runAll();
    const status = feeder.signInStatus();
    assert.deepEqual([status.phase, status.allowing, status.allowRefused], [Phase.Reading, false, refused]);
    assert.equal(store.get('nocturne.session').accessToken, 'at');
    await timers.runAll();
    assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/device').length, 1, 'it does not ask again by itself');
  }
});

test('a request to allow more that fails is on the page, not on the watch', async () => {
  const { feeder, outbox } = setup({
    settings: configured, store: signedIn,
    routes: Object.assign({}, withLink, { 'POST /api/oauth/device': new NetworkError('network') })
  });
  feeder.start();
  await settle();
  const shown = outbox.sent.length;
  await feeder.signIn('you.nocturne.run', [Feature.Health]);
  await settle();
  assert.equal(feeder.signInStatus().problem, Notice.Unreachable);
  assert.equal(outbox.sent.length, shown);
});

test('what is allowed already is not asked for again', async () => {
  const scoped = { ...signedIn['nocturne.session'], scope: `${SCOPES} stepcount.readwrite heartrate.readwrite` };
  const { feeder, server } = setup({ settings: configured, store: { 'nocturne.session': scoped }, routes: withLink });
  feeder.start();
  await settle();
  await feeder.signIn('you.nocturne.run', [Feature.Health]);
  await settle();
  assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/device').length, 0);
});

test('a lost answer to the approval never sends the used code again', async () => {
  const granted = { status: 200, json: { access_token: 'at-2', refresh_token: 'rt-2', expires_in: 3600, scope: `${SCOPES} stepcount.readwrite heartrate.readwrite` } };
  const s = setup({
    settings: configured, store: signedIn,
    routes: approvedMore([new NetworkError('timeout'), new NetworkError('network'), granted])
  });
  s.feeder.start();
  await settle();
  await s.feeder.signIn('you.nocturne.run', [Feature.Health]);
  await settle();
  await s.timers.runAll(); // the code: its answer is lost, and so is the first question about the grant
  await s.timers.runAll();
  const exchanges = s.server.requests.filter((r) => r.route === 'POST /api/oauth/token').map((r) => r.form.grant_type);
  assert.deepEqual(exchanges, ['urn:ietf:params:oauth:grant-type:device_code', 'refresh_token', 'refresh_token']);
  assert.deepEqual(s.feeder.signInStatus().allowed, [Feature.Health]);
  assert.equal(s.feeder.signInStatus().allowing, false);
});

test('a lost answer before the approval goes on waiting for it', async () => {
  const same = { status: 200, json: { access_token: 'at-2', refresh_token: 'rt-2', expires_in: 3600, scope: SCOPES } };
  const granted = { status: 200, json: { access_token: 'at-3', refresh_token: 'rt-3', expires_in: 3600, scope: `${SCOPES} stepcount.readwrite heartrate.readwrite` } };
  const s = setup({
    settings: configured, store: signedIn, routes: approvedMore([new NetworkError('network'), same, granted])
  });
  s.feeder.start();
  await settle();
  await s.feeder.signIn('you.nocturne.run', [Feature.Health]);
  await settle();
  await s.timers.runAll();
  assert.equal(s.feeder.signInStatus().code, 'ABCD-EFGH');
  await s.timers.runAll();
  assert.deepEqual(s.feeder.signInStatus().allowed, [Feature.Health]);
});

const sendsHealth = Object.assign({}, configured, { [SettingKey.SendHealth]: true });
const mayHealth = {
  'nocturne.session': { ...signedIn['nocturne.session'], scope: `${SCOPES} stepcount.readwrite heartrate.readwrite` }
};

test('the watch is asked for its minutes after a reading, when that is turned on', async () => {
  const on = setup({ settings: sendsHealth, store: mayHealth });
  on.feeder.start();
  await settle();
  assert.equal(on.outbox.sent.filter((m) => m[Key.HealthFrom]).length, 1);
  const off = setup({ settings: configured, store: mayHealth });
  off.feeder.start();
  await settle();
  assert.equal(off.outbox.sent.filter((m) => m[Key.HealthFrom]).length, 0);
});

test('a sign-out or another server turns the sending of health data off', async () => {
  const signedOut = setup({ settings: { ...sendsHealth, [SettingKey.SignOut]: true }, store: mayHealth });
  await signedOut.feeder.settingsSaved(SERVER);
  const moved = setup({ settings: sendsHealth, store: mayHealth });
  await moved.feeder.settingsSaved('https://old.nocturne.run');
  const fromPage = setup({ settings: sendsHealth, store: mayHealth });
  await fromPage.feeder.signIn('other.nocturne.run', []);
  for (const { store } of [signedOut, moved, fromPage]) {
    assert.equal(store.get('clay-settings')[SettingKey.SendHealth], false);
    assert.equal(store.get('clay-settings')[SettingKey.ShareValues], false);
  }
  const kept = setup({ settings: sendsHealth, store: mayHealth });
  await kept.feeder.settingsSaved(SERVER);
  assert.equal(kept.store.get('clay-settings')[SettingKey.SendHealth], true);
});

const showsAlerts = Object.assign({}, configured, { [SettingKey.ShowAlerts]: true });
const mayAlerts = { 'nocturne.session': { ...signedIn['nocturne.session'], scope: `${SCOPES} alerts.read` } };
const withAlarm = (alarm) => ({
  status: 200, json: { ...routes['GET /api/v4/summary'].json, alarmKnown: true, alarm }
});
const urgentLow = { level: 2, message: 'Urgent low', triggeredMills: NOW - 1000, isSilenced: false };

test('with alerts on, the server is read each minute, and what is new is sent at once', async () => {
  const s = setup({
    settings: showsAlerts, store: mayAlerts,
    routes: Object.assign({}, routes, { 'GET /api/v4/summary': [withAlarm(null), withAlarm(null), withAlarm(urgentLow), withAlarm(null)] })
  });
  let now = NOW;
  s.feeder._now = () => now;
  const minute = async () => { now += 60 * 1000; await s.timers.runAll(); };
  s.feeder.start();
  await settle();
  assert.deepEqual(s.timers.delays(), [60 * 1000]);
  assert.equal(s.outbox.sent.length, 1);
  await minute();
  assert.equal(s.outbox.sent.length, 1, 'nothing new');
  await minute();
  assert.equal(s.outbox.sent.at(-1)[Key.AlertText], 'Urgent low');
  await minute();
  assert.equal(s.outbox.sent.at(-1)[Key.AlertLevel], 0);
  const sent = s.outbox.sent.length;
  for (let i = 0; i < 4; i++) await minute();
  assert.equal(s.outbox.sent.length, sent + 1, 'the watch hears within ten minutes that the alerts are still read');
});

test('the watch hears that alerts were turned on or off also when the server does not answer', async () => {
  const down = Object.assign({}, routes, { 'GET /api/v4/summary': new NetworkError('network') });
  const on = setup({ settings: showsAlerts, store: mayAlerts, routes: down });
  on.feeder.start();
  await settle();
  on.feeder.refresh();
  assert.deepEqual(on.expected, [120, 1], 'the last read failed, so none is due');
  on.store.set('clay-settings', configured);
  await on.feeder.settingsSaved(SERVER);
  await settle();
  assert.deepEqual(on.expected, [120, 1, 0]);
  on.feeder.refresh();
  assert.deepEqual(on.expected, [120, 1, 0, 0], 'a watch that was out of reach asks when it is back');

  const signedOut = setup({ settings: showsAlerts, routes: down });
  signedOut.feeder.start();
  await settle();
  assert.equal(signedOut.feeder.phase(), Phase.SigningIn);
  signedOut.feeder.refresh();
  assert.deepEqual(signedOut.expected, [120, 1]);
  signedOut.store.set('clay-settings', configured);
  await signedOut.feeder.settingsSaved(SERVER);
  assert.deepEqual(signedOut.expected, [120, 1, 0], 'also while the sign-in waits for approval');
  const noServer = setup({ settings: { [SettingKey.ShowAlerts]: true } });
  noServer.feeder.start();
  assert.deepEqual(noServer.expected, [0]);
});

test('an alert that the watch did not take is sent again with the next read', async () => {
  const s = setup({
    settings: showsAlerts, store: mayAlerts, routes: Object.assign({}, routes, { 'GET /api/v4/summary': withAlarm(urgentLow) })
  });
  s.feeder.start();
  await settle();
  s.outbox.onDropped();
  await s.timers.runAll();
  assert.equal(s.outbox.sent.filter((m) => m[Key.AlertText] === 'Urgent low').length, 2);
});
