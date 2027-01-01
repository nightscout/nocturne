const test = require('node:test');
const assert = require('node:assert/strict');
const configPage = require('../src/pkjs/config-page');
const { Feature } = require('../src/pkjs/nocturne');
const config = require('../src/pkjs/config');
const { MessageType, answer } = require('../src/pkjs/config-messages');
const { Phase } = require('../src/pkjs/feeder');
const { SettingKey, ItemId } = require('../src/pkjs/settings');
const { settle } = require('./fakes');

const base = {
  phase: Phase.NoServer, server: '', code: '', link: '', address: '', problem: '', mayNeedPermission: false,
  allowed: [], allowing: false, allowRefused: false, health: { problem: '', sentTo: 0 }
};
const connecting = Object.assign({}, base, { phase: Phase.SigningIn, server: 'you.nocturne.run' });
const waiting = Object.assign({}, connecting, {
  code: 'ABCD-EFGH', link: 'https://you.nocturne.run/oauth/device?user_code=ABCD-EFGH', address: 'you.nocturne.run/oauth/device'
});
const signedIn = Object.assign({}, base, { phase: Phase.Reading, server: 'you.nocturne.run' });

function item(value) {
  const element = { textContent: '' };
  const handlers = {};
  return {
    element,
    hidden: false,
    $manipulatorTarget: [element],
    get: () => value,
    set(next) { value = next; },
    type(next, event) { value = next; handlers[event || 'input'](); },
    on(event, handler) { handlers[event] = handler; },
    click: () => handlers.click(),
    show() { this.hidden = false; },
    hide() { this.hidden = true; }
  };
}

// Runs the page's script, rebuilt from its text as Clay sends it, against a page with `bridge`.
function open(status, bridge, address, toggle) {
  const items = {
    [SettingKey.ServerUrl]: item(address || ''),
    [ItemId.SignInButton]: item(),
    [ItemId.SignInStatus]: item(),
    steps: item(toggle),
    share: item(toggle)
  };
  let build;
  let poll;
  const clay = {
    EVENTS: { AFTER_BUILD: 'AFTER_BUILD' },
    meta: {
      userData: {
        Phase, MessageType, status, Feature,
        features: [{ key: 'steps', feature: Feature.Health, name: 'send your steps' }],
        consents: ['steps', 'share'],
        serverKey: SettingKey.ServerUrl, buttonId: ItemId.SignInButton, statusId: ItemId.SignInStatus
      }
    },
    on: (event, handler) => { build = handler; },
    getItemByMessageKey: (key) => items[key],
    getItemById: (id) => items[id]
  };
  const document = { addEventListener: () => {} };
  const script = new Function('window', 'document', 'setInterval', `return (${configPage.toString()});`)(
    { Pebble: bridge }, document, (callback) => { poll = callback; }
  );
  script.call(clay);
  build();
  return {
    server: items[SettingKey.ServerUrl],
    button: items[ItemId.SignInButton],
    share: items.share,
    toggle: { set(value) { items.steps.type(value, 'change'); }, get: () => items.steps.get() },
    text: () => items[ItemId.SignInStatus].element.textContent,
    poll: async () => { poll(); await settle(); }
  };
}

function pebble(replies) {
  const sent = [];
  const opened = [];
  return {
    sent,
    opened,
    sendMessage(target, message) {
      sent.push(Object.assign({ target }, message));
      return Promise.resolve(replies.length > 1 ? replies.shift() : replies[0]);
    },
    openUrl(url) {
      opened.push(url);
      return Promise.resolve(true);
    }
  };
}

test('one tap signs in: the browser opens once, and the page then says so', async () => {
  const app = pebble([connecting, waiting, waiting, signedIn]);
  const page = open(base, app, 'you.nocturne.run');
  page.button.click();
  await settle();
  assert.deepEqual(app.sent, [{ target: 'pkjs', type: MessageType.SignIn, serverUrl: 'you.nocturne.run', features: [] }]);
  assert.deepEqual(app.opened, []);
  await page.poll();
  await page.poll();
  assert.deepEqual(app.opened, [waiting.link]);
  assert.match(page.text(), /ABCD-EFGH/);
  await page.poll();
  assert.equal(page.text(), 'Signed in to you.nocturne.run.');
  assert.equal(page.button.hidden, true);
  await page.poll();
  assert.equal(app.sent.length, 4, 'a finished sign-in is not read again');
});

test('the page opened again offers the same link', async () => {
  const app = pebble([waiting]);
  const page = open(waiting, app, 'you.nocturne.run');
  assert.equal(page.button.element.textContent, 'Open the sign-in page');
  page.button.click();
  await settle();
  assert.deepEqual(app.opened, [waiting.link]);
  assert.deepEqual(app.sent, []);
});

test('an edited address offers a new sign-in and drops the old state', async () => {
  const app = pebble([connecting]);
  const page = open(signedIn, app, 'you.nocturne.run');
  assert.equal(page.button.hidden, true);
  page.server.type('other.nocturne.run');
  assert.equal(page.button.hidden, false);
  assert.equal(page.text(), '');
  page.button.click();
  await settle();
  assert.equal(app.sent[0].serverUrl, 'other.nocturne.run');
});

test('a keyboard event after the tap does not cancel the sign-in', async () => {
  const app = pebble([connecting, waiting]);
  const page = open(base, app, '');
  page.server.type('you.nocturne.run');
  page.button.click();
  page.server.type('you.nocturne.run');
  await settle();
  await page.poll();
  assert.deepEqual(app.opened, [waiting.link]);
});

test('the server field takes an address without its scheme', () => {
  const field = config.items.flatMap((entry) => entry.items || []).find((entry) => entry.messageKey === SettingKey.ServerUrl);
  assert.notEqual(field.attributes.type, 'url');
});

test('an empty address asks for one', () => {
  const app = pebble([connecting]);
  const page = open(base, app);
  page.button.click();
  assert.equal(page.text(), 'Enter your Nocturne server first.');
  assert.deepEqual(app.sent, []);
});

test('a watchface that does not answer is reported', async () => {
  const page = open(base, pebble([{ error: "no script called 'pkjs'" }]), 'you.nocturne.run');
  page.button.click();
  await settle();
  assert.match(page.text(), /did not answer/);
});

test('an older Pebble app gets no button, and the address and code as text', () => {
  const first = open(base, undefined);
  assert.equal(first.button.hidden, true);
  assert.match(first.text(), /Save, then open this page again/);
  const again = open(waiting, undefined, 'you.nocturne.run');
  assert.match(again.text(), /you\.nocturne\.run\/oauth\/device and enter the code/);
});

test('a connection the phone may be holding back points at the shield, and then goes on', async () => {
  const held = Object.assign({}, connecting, { problem: 'Cannot connect to Nocturne', mayNeedPermission: true });
  const app = pebble([connecting, held, waiting]);
  const page = open(base, app, 'you.nocturne.run');
  page.button.click();
  await settle();
  assert.match(page.text(), /shield/);
  await page.poll();
  assert.match(page.text(), /^Cannot connect to Nocturne\. Tap the shield/);
  await page.poll();
  assert.deepEqual(app.opened, [waiting.link], 'the browser still opens without a second tap');
});

test('Clay can paste the script and the items into the page', () => {
  [configPage.toString(), JSON.stringify(config)].forEach((text) => {
    assert.doesNotMatch(text, /\$[$&`'\d<]|<\/script/i);
  });
});

test('the feeder answers only the messages it knows', () => {
  const calls = [];
  const feeder = { signIn: (url) => calls.push(url), signInStatus: () => connecting, retrySignIn: () => calls.push('retry') };
  assert.equal(answer(feeder, { type: MessageType.Status }), connecting);
  assert.equal(answer(feeder, { type: MessageType.SignIn, serverUrl: 'x' }), connecting);
  assert.deepEqual(calls, ['retry', 'x']);
  assert.ok(answer(feeder, { type: 'Other' }).error);
  assert.ok(answer(feeder, null).error);
});

test('a part that is turned on asks for its permission, and the page stays signed in', async () => {
  const allowing = { ...signedIn, allowing: true };
  const waitingToAllow = { ...allowing, code: waiting.code, link: waiting.link, address: waiting.address };
  const allowed = { ...signedIn, allowed: [Feature.Health] };
  const app = pebble([allowing, waitingToAllow, allowed]);
  const page = open(signedIn, app, 'you.nocturne.run', false);
  assert.equal(page.button.hidden, true);

  page.toggle.set(true);
  assert.equal(page.button.hidden, false);
  assert.equal(page.button.element.textContent, 'Allow in Nocturne');
  assert.equal(page.text(), 'Signed in to you.nocturne.run. To send your steps, allow it in Nocturne.');

  page.button.click();
  await settle();
  assert.deepEqual(app.sent[0].features, [Feature.Health]);
  await page.poll();
  assert.deepEqual(app.opened, [waiting.link]);
  assert.match(page.text(), /^Signed in to you\.nocturne\.run\. Code: ABCD-EFGH/);
  await page.poll();
  assert.equal(page.text(), 'Signed in to you.nocturne.run.');
  assert.equal(page.button.hidden, true);
});

test('the page says when the permission was refused or could not be asked for', () => {
  const refused = open({ ...signedIn, allowRefused: true }, pebble([signedIn]), 'you.nocturne.run', true);
  assert.match(refused.text(), /You did not allow it in Nocturne/);
  const failed = open({ ...signedIn, problem: 'Cannot connect to Nocturne' }, pebble([signedIn]), 'you.nocturne.run', true);
  assert.match(failed.text(), /Cannot connect to Nocturne\. Try again/);
});

test('another address turns off in the page too what the person agreed to for the last one', () => {
  const page = open({ ...signedIn, allowed: [Feature.Health] }, pebble([signedIn]), 'you.nocturne.run', true);
  page.server.type('you.nocturne.run');
  assert.equal(page.toggle.get(), true, 'the same address is no change');
  page.server.type('other.nocturne.run');
  assert.equal(page.toggle.get(), false, 'or Save would turn it on for the new server');
  assert.equal(page.share.get(), false);
});
