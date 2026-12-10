const test = require('node:test');
const assert = require('node:assert/strict');
require('./setup');
const { NocturneClient, SignInResult, SignedOutError, normalizeServer, SOFTWARE_ID } = require('../src/pkjs/nocturne');
const { GlucoseUnit } = require('../src/pkjs/models');
const { memoryStore, scriptedServer } = require('./fakes');

const SERVER = 'https://you.nocturne.run';
const NOW = 1_000_000;

const registered = { status: 200, json: { client_id: 'client-1' } };
const deviceGrant = {
  status: 200,
  json: { device_code: 'dev-1', user_code: 'ABCD-EFGH', verification_uri: `${SERVER}/oauth/device`, interval: 5, expires_in: 600 }
};
const tokens = { status: 200, json: { access_token: 'at-1', refresh_token: 'rt-1', expires_in: 3600 } };

function client(routes, store) {
  const server = scriptedServer(routes);
  return { server, client: new NocturneClient(server.request, store || memoryStore(), () => NOW) };
}

test('a server address gets a scheme and loses its trailing slash', () => {
  assert.equal(normalizeServer(' you.nocturne.run/ '), SERVER);
  assert.equal(normalizeServer('http://localhost:1612'), 'http://localhost:1612');
  assert.equal(normalizeServer(''), '');
});

test('sign-in registers as the known Pebble client and returns the code to show', async () => {
  const { server, client: nocturne } = client({
    'POST /api/oauth/register': registered,
    'POST /api/oauth/device': deviceGrant
  });
  const grant = await nocturne.beginSignIn(SERVER);
  assert.equal(grant.userCode, 'ABCD-EFGH');
  assert.equal(grant.interval, 5);
  assert.equal(server.requests[0].json.software_id, SOFTWARE_ID);
  assert.equal(server.requests[1].form.client_id, 'client-1');
});

test('a forgotten registration registers again once', async () => {
  const { server, client: nocturne } = client({
    'POST /api/oauth/register': registered,
    'POST /api/oauth/device': [{ status: 400, json: { error: 'invalid_client' } }, deviceGrant]
  });
  const grant = await nocturne.beginSignIn(SERVER);
  assert.equal(grant.deviceCode, 'dev-1');
  assert.equal(server.requests.filter((r) => r.route === 'POST /api/oauth/register').length, 2);
});

test('each poll of the sign-in reads as a SignInResult', async () => {
  const { client: nocturne } = client({
    'POST /api/oauth/token': [
      { status: 400, json: { error: 'authorization_pending' } },
      { status: 400, json: { error: 'slow_down' } },
      { status: 400, json: { error: 'access_denied' } },
      { status: 400, json: { error: 'expired_token' } },
      tokens
    ]
  });
  const results = [];
  for (let i = 0; i < 5; i++) {
    results.push(await nocturne.completeSignIn(SERVER, 'dev-1'));
  }
  assert.deepEqual(results, [
    SignInResult.Pending, SignInResult.SlowDown, SignInResult.Denied, SignInResult.Expired, SignInResult.Complete
  ]);
  assert.ok(nocturne.isSignedIn(SERVER));
});

test('a rejected access token is refreshed once, then the read is retried', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'client-1', accessToken: 'old', refreshToken: 'rt-0', expiresAt: NOW + 3_600_000 }
  });
  const { server, client: nocturne } = client({
    'GET /api/v4/summary': [{ status: 401, json: null }, { status: 200, json: { current: null } }],
    'POST /api/oauth/token': tokens
  }, store);
  const body = await nocturne.summary(SERVER, 3);
  assert.deepEqual(body, { current: null });
  const reads = server.requests.filter((r) => r.route === 'GET /api/v4/summary');
  assert.deepEqual(reads.map((r) => r.headers.Authorization), ['Bearer old', 'Bearer at-1']);
});

test('reads that find the token expired together share one refresh', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'client-1', accessToken: 'old', refreshToken: 'rt-0', expiresAt: 0 }
  });
  const { server, client: nocturne } = client({
    'GET /api/v4/summary': { status: 200, json: { current: null } },
    'GET /api/v1/status': { status: 200, json: { settings: { units: 'mmol' } } },
    'POST /api/oauth/token': tokens
  }, store);
  await Promise.all([nocturne.summary(SERVER, 3), nocturne.units(SERVER), nocturne.summary(SERVER, 3)]);
  const refreshes = server.requests.filter((r) => r.route === 'POST /api/oauth/token');
  assert.equal(refreshes.length, 1, 'a second use of rt-0 would revoke the grant');
});

test('a token refused after another read replaced it is not refreshed again', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'client-1', accessToken: 'old', refreshToken: 'rt-0', expiresAt: NOW + 3_600_000 }
  });
  const { server, client: nocturne } = client({
    'GET /api/v4/summary': [{ status: 401, json: null }, { status: 401, json: null }, { status: 200, json: {} }],
    'POST /api/oauth/token': tokens
  }, store);
  await Promise.all([nocturne.summary(SERVER, 3), nocturne.summary(SERVER, 3)]);
  const refreshes = server.requests.filter((r) => r.route === 'POST /api/oauth/token');
  assert.equal(refreshes.length, 1);
});

test('a refused refresh signs the person out', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'client-1', accessToken: 'old', refreshToken: 'rt-0', expiresAt: 0 }
  });
  const { client: nocturne } = client({ 'POST /api/oauth/token': { status: 400, json: { error: 'invalid_grant' } } }, store);
  await assert.rejects(nocturne.summary(SERVER, 3), SignedOutError);
  assert.equal(nocturne.isSignedIn(SERVER), false);
});

test('signing out revokes the token and keeps the registration', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'client-1', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 1 }
  });
  const { server, client: nocturne } = client({ 'POST /api/oauth/revoke': { status: 200, json: null } }, store);
  await nocturne.signOut(SERVER);
  assert.equal(server.requests[0].form.token, 'rt');
  assert.deepEqual(store.get('nocturne.session'), { server: SERVER, clientId: 'client-1' });
});

test('the tenant\'s units come from the status endpoint', async () => {
  const store = memoryStore({
    'nocturne.session': { server: SERVER, clientId: 'c', accessToken: 'at', refreshToken: 'rt', expiresAt: NOW + 3_600_000 }
  });
  const { client: nocturne } = client({ 'GET /api/v1/status': { status: 200, json: { settings: { units: 'mmol' } } } }, store);
  assert.equal(await nocturne.units(SERVER), GlucoseUnit.Mmol);
});
