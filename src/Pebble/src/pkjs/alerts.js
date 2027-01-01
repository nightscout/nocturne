// The alert the watch shows, from the summary. The server's alert engine decides what is an alert,
// how severe it is and whether it is silenced. Nothing here looks at the glucose.

var wire = require('./wire');

var Key = wire.Key;
var AlertLevel = wire.AlertLevel;

// How long the watch trusts one answer. Longer than the time between two polls, so that one lost
// message does not raise a false "Alerts not working".
var KNOWN_FOR_SECONDS = 10 * 60;
// An answer that is over at once: the person expects alerts, and there are none to be had.
var NOT_KNOWN_SECONDS = 1;

// A feed has just started: the answer is due within this time. The watch gives itself as long after a
// start of its own (state.rs `ALERTS_START_SECONDS`).
var DUE_SECONDS = 2 * 60;

// V4AlarmState.Level: 1 for a warning rule, 2 for a critical one.
function levelOf(alarm) {
  return alarm.level === 1 ? AlertLevel.Warning : AlertLevel.Urgent;
}

// The fields for the watch when a feed starts, before its first answer. So the watch hears that alerts
// were turned on or off also when the server does not answer.
function toStartFields(isOn) {
  if (!isOn) {
    return toFields(null, false, false);
  }
  var fields = {};
  fields[Key.Source] = wire.Source.Nocturne;
  fields[Key.AlertsFor] = DUE_SECONDS;
  return fields;
}

// The fields for the watch. `isOn`: the person turned alerts on. `isAllowed`: Nocturne lets this app
// read them.
function toFields(summary, isOn, isAllowed) {
  var fields = {};
  fields[Key.Source] = wire.Source.Nocturne;
  if (!isOn) {
    fields[Key.AlertsFor] = 0;
    fields[Key.AlertLevel] = AlertLevel.None;
    return fields;
  }
  if (!isAllowed || !summary || summary.alarmKnown === false) {
    // The alert that the watch holds stays: nobody said that it ended.
    fields[Key.AlertsFor] = NOT_KNOWN_SECONDS;
    return fields;
  }
  var alarm = summary.alarm;
  fields[Key.AlertsFor] = KNOWN_FOR_SECONDS;
  if (alarm && !alarm.isSilenced) {
    fields[Key.AlertLevel] = levelOf(alarm);
    fields[Key.AlertTime] = Math.floor((alarm.triggeredMills || 0) / 1000);
    fields[Key.AlertText] = wire.fit(Key.AlertText, alarm.message || 'Nocturne alert');
  } else {
    fields[Key.AlertLevel] = AlertLevel.None;
  }
  return fields;
}

module.exports = { toFields: toFields, toStartFields: toStartFields, KNOWN_FOR_SECONDS: KNOWN_FOR_SECONDS };
