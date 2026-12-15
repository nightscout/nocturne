---
name: nocturne-alert-rules
description: Plan, build and test alert rules in Nocturne. Use when someone wants an alert for lows, highs, fast falls, signal loss, a stopped loop, site or sensor age, or an escalation to a second person.
license: AGPL-3.0
compatibility: Rules are built in the Nocturne web app by a member who can change alerts. The API route needs the alerts.readwrite scope.
metadata:
  homepage: https://getnocturne.dev/docs/alerts
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Nocturne alert rules

An alert rule has three parts:

1. **A condition**: what Nocturne watches for. One check, or several joined with **all of** /
   **any of**, groups and NOT.
2. **Channels**: where the alert goes (in-app, Discord, Slack, Telegram, WhatsApp, email,
   webhook, device).
3. **What happens afterwards**: severity, repeats, auto-resolve, snoozing.

Nocturne checks rules on each new reading (every 5 minutes for most CGMs), and rules about time
passing (such as signal loss) also every 30 seconds.

## Rules for the agent

- Nocturne alerts are an extra layer. Tell the person to keep the alarms on the CGM, pump and loop
  app switched on.
- Do not choose thresholds or timings for the person, and do not call any number safe. The
  numbers come from the person and their diabetes care team. If they have none yet, show them
  <https://getnocturne.dev/docs/alerts/recipes>, which gives examples, and let them decide.
- Glucose values follow the person's unit (mg/dL or mmol/L). Ask which unit they use and write
  every value in it.

## Workflow

### 1. Ask what the alert is for

- What should it catch? (low, high, fast fall, predicted low, no readings, loop stopped, pump
  suspended, site or sensor age, battery)
- Who must get it, and where? (their phone in-app, a chat app, email, a second person)
- How urgent is it? Must it get through Do not disturb?
- What values and times did they agree with their care team?

### 2. Map it to conditions

Common conditions, grouped as the editor groups them:

| Group | Conditions |
| --- | --- |
| Glucose | Glucose, Glucose bucket, Predicted glucose, Eventual glucose, Rate of change, Glucose change, Lowest or highest glucose, Reading count, Trend, Sensor stale |
| Insulin | IOB, Temp basal, Sensitivity, Time since last bolus |
| Carbs | COB, Carbs needed, Time since last carb |
| Device | Reservoir, Site age, Sensor age, Tracker age, Pump battery, Phone battery, Transmitter battery, Loop has stopped, Loop not enacting, Signal loss, Sensor state |
| Behavior | Pump suspended, Override active, Do not disturb, Pump mode |
| State spans | State active, Sleep session |
| Time | Time of day, Day of week |
| Alerts | Other rule state (for escalation) |

What each one means: <https://getnocturne.dev/docs/alerts/conditions>.

Patterns:

- **Ignore a single odd reading**: add **for at least N min** to the row
  (<https://getnocturne.dev/docs/alerts/sustained>).
- **Stop an alert flickering on and off at the line**: a **clear margin** on the row. A row can
  have a clear margin or "for at least", not both.
- **Only at night, or not after dinner**: **all of** with a **Time of day** row, or NOT around it.
- **Earlier warning on a fast fall**: **any of** with a group (**all of**: glucose below a value
  and rate of change at most a value) (<https://getnocturne.dev/docs/alerts/combining>).
- **Predicted glucose** needs a loop that uploads a forecast (AAPS, Trio, OpenAPS, Loop). With no
  forecast, the rule waits. Keep an ordinary glucose rule as well.
- **Signal loss**: when readings stop, every glucose rule stops with them. Every setup that relies
  on alerts needs a signal loss rule.
- **Escalation**: build the first rule, then a second rule with **Other rule state**: the first
  is unacknowledged for at least N min, sent to the second person. A snooze is not an
  acknowledgement.

### 3. Choose severity and channels

| Severity | Behaviour |
| --- | --- |
| Critical | Always gets through Do not disturb |
| Warning | Default. Silenced by Do not disturb unless "Also alert during Do Not Disturb" is ticked |
| Info | Sent once and marked as acknowledged at once. For reminders |

- A rule with no channel fires and is recorded, but notifies no one.
- A chat channel appears only after that chat app is connected
  (<https://getnocturne.dev/docs/bots>). Email needs setup first
  (<https://getnocturne.dev/docs/alerts/email>).
- **Repeat** sends the alert again every N minutes (1 to 1440) until someone acknowledges it.
  Steps raise its level (1 to 9) after more repeats, and a channel can start at a level. At least
  one channel must start at level 0.

### 4. Build it

Guide the person through the app: **Alerts > New alert**, then four steps:

1. **Type**: Low, High, No readings, and others. **Build your own** (under **More alert types**)
   opens every condition.
2. **Settings**: the level, how long to wait, the hours it applies.
3. **Delivery**: how urgent, and where it goes.
4. **Check**: the editor shows how often the alert would have started in the last 14 days. Send a
   test alert, then **Create alert**.

To change a rule later, or to add auto-resolve or smart snooze, open it from the list and press
**Save**. The tour of the editor: <https://getnocturne.dev/docs/alerts/building-rules>.

### 5. Test it

- **Does it fire at the right times?** In the rule editor, **Replay a past day**, or
  **Alerts > Simulator** for all rules on a chosen day. Replay sends nothing. It does not replay
  snoozes or acknowledgements, and covers at most two days.
- **Does it reach the person?** Send a test alert from the rule.
- Without real data, the playground at <https://getnocturne.dev/docs/alerts/testing> runs the same
  engine on made-up days.

## Afterwards

- **Waiting** on a rule means data is missing; the rule names the source and the cause. After 24
  hours of waiting it sends one notice, and an open alert closes.
- Auto-resolve closes an alert when a second condition is true. Smart snooze extends a snooze
  while chosen conditions hold. See <https://getnocturne.dev/docs/alerts/when-an-alert-fires>.
- Webhook channels receive JSON with a `Kind` field. A receiver must not show a message with an
  unknown `Kind` as a glucose alert. The fields are listed in the building-rules guide.

## Through the API

Rules are at `/api/v4/alert-rules` (scope `alerts.readwrite`). The condition schema is large; read
it from <https://nocturne.run/openapi/nocturne.json> and build the rule in the app first, then
read it back with `GET` to see the shape. Show any rule you create or change to the person before
you save it. See the `nocturne-api` skill for credentials.
