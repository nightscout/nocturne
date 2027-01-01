const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const alerts = require('../src/pkjs/alerts');
const { Key, AlertLevel, Source } = require('../src/pkjs/wire');

const OPENED = Date.UTC(2026, 11, 10, 12, 0, 0);
const alarm = (values) => Object.assign({
  level: 2, type: 'urgent_low', message: 'Urgent low', triggeredMills: OPENED, isAcknowledged: false, isSilenced: false
}, values);
const fields = (summary) => alerts.toFields(Object.assign({ alarmKnown: true, alarm: null }, summary), true, true);

test('an open alert has its level, its name and the time it opened', () => {
  assert.deepEqual(fields({ alarm: alarm() }), {
    [Key.Source]: Source.Nocturne, [Key.AlertsFor]: 600,
    [Key.AlertLevel]: AlertLevel.Urgent, [Key.AlertTime]: OPENED / 1000, [Key.AlertText]: 'Urgent low'
  });
  assert.equal(fields({ alarm: alarm({ level: 1 }) })[Key.AlertLevel], AlertLevel.Warning);
});

test('a level this app does not know is not made quieter', () => {
  assert.equal(fields({ alarm: alarm({ level: 3 }) })[Key.AlertLevel], AlertLevel.Urgent);
});

test('an alert that ended, or is silenced, is cleared on the watch', () => {
  for (const summary of [{}, { alarm: alarm({ isSilenced: true }) }]) {
    assert.equal(fields(summary)[Key.AlertLevel], AlertLevel.None);
    assert.equal(fields(summary)[Key.AlertsFor], 600);
  }
});

test('alerts that could not be read clear nothing, and the watch says that they do not work', () => {
  for (const unread of [
    alerts.toFields({ alarmKnown: false, alarm: null }, true, true),
    alerts.toFields({ alarmKnown: true, alarm: null }, true, false),
    alerts.toFields(null, true, true)
  ]) {
    assert.deepEqual(unread, { [Key.Source]: Source.Nocturne, [Key.AlertsFor]: 1 });
  }
});

test('turned off, the watch expects none', () => {
  const off = alerts.toFields({ alarmKnown: true, alarm: alarm() }, false, true);
  assert.equal(off[Key.AlertsFor], 0);
  assert.equal(off[Key.AlertLevel], AlertLevel.None);
});

test('a name is cut to what the watch keeps, between characters', () => {
  const sent = (message) => fields({ alarm: alarm({ message }) })[Key.AlertText];
  assert.equal(sent('x'.repeat(128)), 'x'.repeat(47));
  assert.equal(sent('\u4f4e'.repeat(128)), '\u4f4e'.repeat(15));
  assert.equal(sent('abc' + '\u{1F600}'.repeat(40)), 'abc' + '\u{1F600}'.repeat(11));
});

test('a start says what the watch may expect before the first answer', () => {
  assert.deepEqual(alerts.toFieldsBefore(true, true), { [Key.Source]: Source.Nocturne, [Key.AlertsFor]: 120 });
  assert.deepEqual(alerts.toFieldsBefore(true, false), { [Key.Source]: Source.Nocturne, [Key.AlertsFor]: 1 });
  assert.deepEqual(alerts.toFieldsBefore(false, true), { [Key.Source]: Source.Nocturne, [Key.AlertsFor]: 0, [Key.AlertLevel]: 0 });
});

test('the levels are those of V4AlarmState', () => {
  const source = fs.readFileSync(path.join(__dirname, '../../Core/Nocturne.Core.Models/Widget/V4AlarmState.cs'), 'utf8');
  assert.match(source, /2 for a critical rule, 1 for a warning rule/);
});
