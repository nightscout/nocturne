# Alert Engine Semantics (Normative)

This document specifies the observable behaviour of the leaf/node alert evaluation engine,
the shared Rust crate `nocturne-alerts-core` that the backend (over `nocturne-alerts-ffi`) and
Prelude (over UniFFI) both run. Every statement here is **normative**, including behaviours
that look like bugs; those are marked **[anomaly]**, and changing one is a deliberate change
to this document, the crate and the corpus together.

The behaviour was first pinned from the C# engine the crate replaced, so some sections still
explain a rule by the C# semantics it keeps (`decimal` arithmetic, `TimeSpan` math). That
engine no longer exists.

The machine-checkable form of this document is the golden corpus in
`tests/Parity/AlertEngineCorpus/`. It is frozen: a committed `.expected.json` is never
regenerated. A new scenario's snapshot is written from the engine with
`NOCTURNE_CORPUS_BLESS=1 cargo test -p nocturne-alerts-core --test parity` (or `--test
replay_parity`) and reviewed like code.

---

## 1. Wire format

### 1.1 JSON options

All condition JSON (rule `condition_params`, `auto_resolve_params`, snooze `conditions`)
has exactly one spelling for every property name and enum value. Anything else is not read:

- property names are **snake_case lower** (`JsonNamingPolicy.SnakeCaseLower`), matched
  **exactly**. A property in another case is a different property, so the tree has an
  unknown property and is missing the operand it was meant to be (§1.4)
- a property name that repeats binds its **last** occurrence
- an enum value is a JSON string that is **exactly** one member's wire name. Another case,
  surrounding whitespace, or an integer (ordinal) names no member
- condition-only enums use snake_case wire names (`TempBasalMetric`: `rate` |
  `percent_of_scheduled`; `TransmitterBatteryMetric`: `voltage_a` | `voltage_b` |
  `resistance` | `days`; `GlucoseBucket`: `very_low` | `low` | `tight_range` | `in_range`
  | `high` | `very_high`; `AlertWeekday`: `sunday` … `saturday`; `TrendBucket`; `SensorState`:
  `warming_up` | `ok` | `calibration_needed` | `error` | `expired` | `no_value`;
  `AlertComparisonOperator`: `>` `>=` `<` `<=` `==`; `ForecastCurve`: `default` | `iob` |
  `cob` | `uam` | `zt`; `AlertLimitFact`: `latest_glucose` | `target_low` | `target_high`; `AlertWindowExtreme`: `min` |
  `max`; the
  composite operator and the `alert_state` `state` words)
- `StateSpanCategory` and `PumpModeState` are domain enums the rest of the API also
  writes, as their **PascalCase member names** (`"Override"`, `"PumpConnectivity"`,
  `"Automatic"`, `"EaseOff"`, …); a condition uses the same names
- a `time_of_day` `timezone` is exactly an IANA tzdb name (§4)

### 1.2 ConditionNode

A node is `{ "type": "<discriminator>", "<payload-field>": { … } }`. The payload field
name equals the type string for every kind (e.g. `"threshold": {…}`,
`"rate_of_change": {…}`, `"alert_state": {…}`). A node holds exactly its `type`, that one
payload, and optionally the rule editor's `_uid` key.

- `type` names a kind only when it is **exactly** that kind's wire string. Any other
  string (`"Threshold"`, `"RateOfChange"`, `"3"`, `"warp_drive"`) names no kind.
- A node with no payload property for its `type`, or a `null` one, has no payload.
- The full discriminator set is the
  `AlertConditionType` enum's `EnumMember` values.

A stored tree names its schema at its root: `"schema_version": 2` on a rule body (the
`condition_params` object), and on the root node of an `auto_resolve_params` or a snooze condition.
No other node carries it, and on one it is an `unknown_field`. A root without it, or with anything
other than the JSON integer `2`, is `unsupported_schema` (§1.4) and nothing else in it is read: the
engine reads schema 2 only. A schema 1 tree is migrated to schema 2 once (§1.5).

### 1.3 Numerics

Glucose, rate, IOB and the other measured values compare as exact decimals (`rust_decimal`,
the C# `decimal` semantics: 28-29 significant digits). Comparisons like `5.5 == 5.5` and
boundary cases (`>=` at exactly the threshold) are exact-decimal; binary floats are not
acceptable.

Every duration in a condition is a whole number of minutes, and elapsed time is compared exactly:
the duration from the anchor to `now`, to the nanosecond the two instants carry, against the bound's
minutes × 60 seconds, by the leaf's operator. That holds for every elapsed-time leaf (`staleness`,
`site_age`, `sensor_age`, `loop_stale`, `loop_enaction_stale`, `tracker_age`,
`time_since_last_carb`, `time_since_last_bolus`, `time_since_last_fluid`, `signal_loss`), every `for_minutes` and
`sustained`. No elapsed time passes through a binary float or a change of unit, so a bound is
reached at exactly the anchor plus its minutes on every engine: `>=` holds there and `>` does not.

The corpus pins boundary behaviour: the comparison operator and its inclusivity at the exact
bound.

### 1.4 Evaluability

A tree is evaluated only as written. The engine reads a whole tree before evaluating
anything, and rejects it when any node, anywhere, has one of these problems, whether or not
a given tick would reach that node (under an `or` already true, a leaf whose input is null
this tick):

| Reason code | Shape |
|---|---|
| `not_an_object` | a node or payload that is not a JSON object |
| `too_deep` | nesting past the reader's limit (§1.1) |
| `type_missing` | a node with no `type` (a child, or an auto-resolve / snooze root) |
| `unknown_kind` | a `type` that is not exactly a kind's wire string (§1.2) |
| `payload_missing` | a node with no payload for its `type`, or a rule body whose `condition_params` is JSON `null` |
| `condition_missing` | a `null` slot in a composite's `conditions` |
| `unknown_field` | a node property other than `type`, `_uid` and its own kind's payload, or a payload property its kind does not read (names match exactly, §1.1), so a misspelt operand such as `timeoutMinutes` or `Value` is not silently dropped. No field is named: the property is the author's text |
| `field_missing` | a required operand is absent or `null`: every operand except `for_minutes`, `timezone` and `state_span_active` `state`, and the `child` of a `not` or `sustained`. On `threshold`, `predicted` and `eventual_glucose` it is on `value` when neither `value` nor `value_from` is present, and on `fact` when a `value_from` has none (§3, a limit from a fact). On `glucose_count` it is on `count` when neither `count` nor `percent` is present |
| `invalid_field` | a value of the wrong JSON kind, a number out of range, an enum operand that is not a string, or a `timezone` that is not exactly an IANA zone id (§4), a `glucose_count` `count` value that is negative or not whole, or a `percent` value outside 0 to 100 (the field is `count` or `percent`). A problem inside a `glucose_count` `reading`, `count` or `percent` object (an absent, invalid or unknown `operator` or `value`) is reported on that object's name |
| `unknown_value` | an enum operand naming no member (§1.1): the composite `operator`, a comparison `operator`, `alert_state` `state`, `trend` `bucket`, `temp_basal` or `transmitter_battery` `metric`, `pump_state` `mode`, `state_span_active` `category`, a `predicted` `curve`, a `value_from` `fact`, a `glucose_extreme` `of`, or a `glucose_bucket`, `day_of_week`, `sensor_state`, `min_of` or `max_of` list member |
| `list_empty` | a composite's `conditions`, a `glucose_bucket` `buckets`, a `day_of_week` `days` or a `sensor_state` `states` that is absent, `null` or empty, or a `predicted` `min_of` or `max_of` that is present and empty |
| `minutes_not_positive` | a duration `<= 0` that leaves its node never true: `sustained` `minutes`, `signal_loss` `timeout_minutes`, `predicted` `within_minutes` (it looks no way ahead) |
| `minutes_negative` | a negative bound on an elapsed time: `minutes` on `staleness`, `site_age`, `sensor_age`, `loop_stale`, `loop_enaction_stale` and `time_since_*`. Elapsed time is never negative and an absent anchor reads as infinite, so every operator would compare the same way on every tick. `tracker_age` is exempt: its elapsed time is negative before a scheduled event |
| `invalid_time` | a `time_of_day` `from` or `to` that is not exactly `HH:mm` (`"9:00"`, `"24:00"`) |
| `empty_window` | a `time_of_day` whose `from` equals its `to`, a window that never opens |
| `pump_mode_category` | a `state_span_active` on the `PumpMode` category; pump modes are `pump_state`'s |
| `margin_negative` | a `clear_margin` below `0` (§3, clear margin) |
| `margin_on_equality` | a `clear_margin` above `0` on an `==` comparison, which has no side to widen (§3, clear margin) |
| `margin_past_zero` | a `rate_of_change` or `glucose_change` `clear_margin` above the size of its `value`, which would carry the limit past zero (§3, clear margin) |
| `margin_under_sustained` | a `clear_margin` above `0` on a leaf anywhere under a `sustained` (§3, clear margin) |
| `selector_conflict` | a `predicted` with more than one of `curve`, `min_of` and `max_of` (§3, forecast curves), or a `glucose_count` with both `count` and `percent` (§3, windows); the field is the second present, in that order |
| `limit_conflict` | a `threshold`, `predicted` or `eventual_glucose` with both `value` and `value_from` (§3, a limit from a fact); the field is `value_from` |
| `offset_out_of_range` | a `value_from` `offset` more than 1000 either side of `0` (§3, a limit from a fact); the field is `offset` |
| `window_out_of_range` | a `window_minutes` that is a whole number outside 5 to 180 (§3, windows); the field is `window_minutes` |
| `unsupported_schema` | a tree whose root does not carry `"schema_version": 2` (§1.2); the field is `schema_version`, the path the root's, and it is the tree's only problem, unless the document nests too deep to be read at all (`too_deep`, §1.1) |
| `self_reference` | a `threshold` whose `value_from` names `latest_glucose`, which compares the reading with itself plus a constant, so its answer never depends on the reading (§3, a limit from a fact); the field is `value_from` |

`clear_margin` is an optional member added after the first release. An engine older than it
declares the property on no kind, so it reads a tree that carries one as having an `unknown_field`
and does not evaluate it: a rule with a margin is skipped, with its unevaluable notice, by a host
still running such an engine, never evaluated without its margin.

`value_from` on `threshold`, `predicted` and `eventual_glucose` (§3, a limit from a fact) is read the
same way by an engine older than it: an `unknown_field`, so a rule whose limit names a fact is skipped
there, with its unevaluable notice, never evaluated against a number it does not have. A limit written
as `value` reads on every engine as it always has. Such an engine also ignores the context's
`target_low` and `target_high` (§4), as it ignores any member it does not know.

`curve`, `min_of` and `max_of` on `predicted` (§3, forecast curves) are read the same way by an
engine older than them: an `unknown_field`, so a rule that selects a curve is skipped there, never
evaluated against `default`. `eventual_glucose` and `carbs_required` are kinds such an engine does
not have: an `unknown_kind`, so a rule with either is skipped. A `predicted` with no selector reads
on every engine as it always has.

`glucose_change`, `glucose_count` and `glucose_extreme` (§3, windows) are kinds an engine older than
them does not have: an `unknown_kind`, so a rule with one is skipped there. Such an engine ignores the
context's `glucose_series` (§4).

A tree that cannot be evaluated:

- Rule body: the rule is skipped — no root, leaves, tracker transition, auto-resolve or
  timer writes. The driver returns `skipped` and the `evaluate` envelope returns an error,
  which the host's per-rule catch treats as the same skip, so a live alert keeps its state
  rather than resolving. The host tells the rule's recipients once per version of the body,
  through the rule's channels at its severity and behind the Do Not Disturb gate its excursions
  pass, that it cannot fire until it is edited (`UnevaluableRuleNotice`). Only the alert sweep
  sends it, every run, so it does not wait for a reading and evaluation never waits on it; a
  run that stops between recording the notice and dispatching it is made good by the next. Once
  the delivery rows are written it behaves as an excursion's dispatch does: a channel whose
  provider fails is recorded failed and is not retried. The notice is a payload of kind
  `unevaluable`, with no glucose value, and is never raised on the Nightscout `/alarm`
  namespace or broadcast to the alerts hub. It is resolved when the body can be evaluated
  again, when it changes to another that cannot, and when the rule is disabled or deleted. Each
  sweep run also resolves any notice whose rule is no longer enabled or no longer has that
  broken version, whatever path missed it, so a rule enabled again while still broken is told
  again. A standing notice's excursion ends at `infinity` (so the 24-hour history clamp never
  hides it) and every query over `alert_excursions` and `alert_instances` excludes notices
  through `AlertExcursionQueries` unless it states why it need not.
- Auto-resolve tree: never resolves (§7 step 5, as for malformed JSON).
- Snooze conditions: the snooze clears.

The rule still fires in both cases, so the host tells the rule's recipients, through the rule's
channels, that its auto-resolve or smart snooze does nothing until it is edited: a payload of kind
`partly_unevaluable`. Since the rule still fires, the notice wakes no one: it is sent at `info`
severity and never through Do Not Disturb, whatever the rule's severity and `allow_through_dnd`.
A stored repeat policy that the engine refuses (§6.5.7) is a third such part: the rule fires but
does not repeat. When it is the only part that cannot be evaluated, the notice is of kind
`repeat_unevaluable` instead, and names the repeat settings; with a broken tree as well, it is
`partly_unevaluable`. It is versioned by the parts that cannot be evaluated, each as the engine is
handed it, so an edit to the body, to a part that can be evaluated or to the rest of the client
configuration does not send it again, and a notice whose parts change from or to the repeat policy
alone is sent again, since it names other parts. Fixing one of two broken trees leaves it standing for the other; an edit to a
broken tree, or a tree that newly cannot be evaluated, sends it again. It is resolved as the
body's notice is. A rule whose body cannot be evaluated either is sent only the body's notice.

A rule body can also name, in an `alert_state` leaf, a rule that is gone. The engine reads one tree at a
time and cannot see it, so the host finds it (`RuleReferenceResolver.MissingTargets`) and reports it as
an issue of the body with the reason `not_found` on `alert_id`. The host leaves such a rule out of
evaluation (§7), and it can only be made to fire by an edit, so it is treated as a body that cannot be
evaluated: its recipients are sent the `unevaluable` notice for that version of the body, the rule's
stored problems list it, and it does not count as covering lows. A save that leaves the rule on, and the
switch or setup save that turns it on, are refused with a 400; a save that leaves it off is not. A delete
takes the lock those writes check under, so it cannot land between the check and the save. A rule that reads one
that is only turned off is left out of evaluation too, and is not reported.

An auto-resolve or snooze tree can also name, in an `alert_state` leaf, a rule that is deleted. The leaf
would read as not firing (§3), so `not(alert_state X firing)` would resolve each alert as it opens. The
engine reads one tree at a time and cannot see that the rule is gone, so the host treats such a tree as
one that cannot be evaluated, whatever else is in it: it sends the rule with auto-resolve off, does not
evaluate the snooze conditions, which clears the snooze, and reports the leaf as an issue of its tree
with the reason `not_found` on `alert_id`. The rule's recipients get the `partly_unevaluable` notice, and
a save that leaves the rule on is refused with a 400. A delete is refused while a tree a rule uses, the
body or one of these, names the rule. When the backend cannot read which rules exist, it takes each rule
such a tree names as deleted for that pass, except that a rule awaiting its re-arm (§6.3) keeps its
auto-resolve tree, since turning it off would re-arm the rule and open an alert. Replay leaves out the same auto-resolve trees, by the rules
that exist now. A rule that is turned off still exists: a tree that names one is evaluated, with that
rule not firing.

The crate's `validate` entry point reports every problem in a rule's evaluated trees, in
pre-order. A problem with one operand does not hide a problem between others of its node.
`AlertRulesController` returns them as a 400, and a rule's stored problems are
shown in the rule editor. Each issue carries its scope (`condition`, `auto_resolve`,
`snooze`), the node's condition path (§2.3; a null slot's path ends in `.`), the reason
code and, where there is one, the field. Reason codes never carry payload values.

### 1.5 Schema 1 and its migration

Schema 1 is the shape trees were stored in before the schema was named. It differs from schema 2 in
five kinds, and `migrate_v1_to_v2` rewrites each as below. A schema 1 root carries no
`schema_version`.

| Kind | Schema 1 | Schema 2 |
|---|---|---|
| `threshold` | `direction`: `below` \| `above` | `operator`: `<` \| `>` (any operator in schema 2) |
| `rate_of_change` | `direction`: `falling` \| `rising`, `rate` | falling `r` ⇒ `operator: "<="`, `value: -r`; rising `r` ⇒ `operator: ">="`, `value: r` |
| `staleness` | `value` (minutes) | `minutes` |
| `site_age` | `value` (hours, a decimal) | `minutes`: `value` × 60 |
| `sensor_age` | `value` (days, a decimal) | `minutes`: `value` × 1440 |

Every other operand is copied as it is, `_uid` included, and `schema_version: 2` is added at the
root. A tree that already names schema 2 is left alone, so the migration can run again. An age
that is not a whole number of minutes is rounded so the leaf, read through the `not`s above it, is
true at least wherever it was: down for `>`, `>=` and `==`, up for `<` and `<=`, the other way round
under an odd number of `not`s. An auto-resolve tree or a snooze condition being true closes or holds
back an alert, so there the leaf is true at most wherever it was: its root counts as one `not`. One past the 32-bit range is held at its end. Either is reported as
rounded, and the host asks for the rule to be reviewed. A negative age is copied as negative minutes,
which schema 2 refuses (`minutes_negative`).

The migration fails, and the tree stays as it is (so `unsupported_schema`), where it cannot read
what it has to rewrite or descend into: a node that is not an object, or has no `type` naming a
kind or no payload object; a composite without its `conditions` array or with a `null` slot; a
`not` or `sustained` without its `child`; a rewritten operand of the wrong JSON kind or naming no
member; a `rate` without a `direction`; a negative `rate` with a `clear_margin`, which schema 1 read
as `margin_past_zero`; an age between minutes without an `operator`; a payload
that already has an operand's schema 2 name; or a root naming any schema but `2`. None of those
trees could be evaluated as schema 1 either. An operand the migration rewrites that is absent stays
absent, so the tree reports it as schema 1 did.

A tree evaluates under schema 2 as it did under schema 1, except at an exact elapsed-time bound,
where schema 1 compared in `double` and, for some leaves, cast to decimal (the retired anomaly 6,
§10): `staleness`, `loop_stale`, `loop_enaction_stale`, `tracker_age`, `site_age` and `sensor_age`
read `(decimal)(now − anchor).TotalMinutes` (or `TotalHours`, `TotalDays`), and `for_minutes`,
`sustained` and `time_since_*` read `TotalMinutes` as a `double`.

---

## 2. Tree structure, leaf identity, and paths

### 2.1 Containers

Exactly three kinds are containers: `composite` (N children), `not` (1 child),
`sustained` (1 child). Everything else is a leaf.

A container always has its children: one without them cannot be evaluated (§1.4).

### 2.2 Leaf IDs and node IDs

Pre-order depth-first, left-to-right. Containers are unwrapped (never receive IDs);
every non-container node gets the next sequential ID starting at 0. ID space is
per-rule-tree per call.

A **node ID** counts every node in the same order, containers included, so the root is 0.

### 2.3 Condition paths

Paths are the **persistent identity for sustained state** (in the backend,
`alert_condition_timers` for runs and `alert_condition_not_true` for not-true instants, each
keyed by `(rule_id, path)`, §3). The Rust crate owns path generation and must match
byte-for-byte:

- Root segment: the root node's kind, **no index**.
  - In the live orchestrator the root path is the **canonical wire string** of the
    rule's `ConditionType` (`AlertConditionTypeNames.ToWireString`).
  - Auxiliary evaluation scopes use reserved roots instead: **`auto_resolve`** (both the
    per-reading and sweep auto-resolve paths) and **`snooze`** (smart-snooze condition
    evaluation). Same `(rule_id, path)` timer rows are intentionally shared between the
    per-reading and sweep variants of the same scope.
- Each descendant appends `[{childIndex}].{child.Type}`, the child's wire string (§1.2).
  An issue on a node that cannot be read (§1.4) names its `type` as written, or an empty
  segment when it has none. `not` and `sustained` children are always index `[0]`.
- Example: `composite[0].sustained[0].threshold`, `composite[1].not[0].iob`.

### 2.4 Evaluation order

Every node evaluates to **true**, **false** or **unknown**. A node is unknown when a fact it
compares is one the host has not got (§3), as opposed to a state whose absence is itself the
answer. The connectives are Kleene's strong three-valued logic:

| `a` | `b` | `a and b` | `a or b` | `not a` |
|---|---|---|---|---|
| true | true | true | true | false |
| true | false | false | true | false |
| true | unknown | unknown | true | false |
| false | false | false | false | true |
| false | unknown | false | unknown | true |
| unknown | unknown | unknown | unknown | unknown |

So `and` is false when any child is false, else unknown when any is unknown, else true; `or`
is true when any child is true, else unknown when any is unknown, else false; `not` keeps
unknown. `not(threshold above 180)` with no reading is unknown, not true.

`composite` evaluates **every child, in document order, with no short-circuit**, then
combines the results. A child is evaluated whatever an earlier sibling returned, so every
`sustained` descendant sets, keeps or clears its timer on each evaluation of its parent: where
a row sits among its siblings never changes when a rule becomes true. **[normative]**

On the wire (`evaluate`, `evaluate_node`, the replay output) a root, a leaf and a replay
`met` stay booleans, `false` when unknown, with `"unknown": true` beside them only then. A
reader that ignores the flag reads unknown as false; in a leaf log it can then see a point
whose `value` repeats the one before (unknown, then false), which changes nothing.

**Why a root is unknown.** An evaluation whose root is unknown names the context facts (§5.2)
that made it so, each with a reason, as `unknown_facts` beside the root in the `evaluate`
result: `[{"fact": "glucose", "reason": "stale"}]`, in the order of §5.2's table, then of the
reasons below. It is reported whatever `on_unknown` says, and is absent when the root is
known. The same evaluation computes it: every node evaluates to its truth and, when unknown,
the set of (fact, reason) pairs it is unknown by.

- A leaf is unknown by the fact and reason its row in §3 gives: the fact its evaluator reads
  (§5.2), and `absent` (the fact, its guard or a field it needs is missing, every forecast curve a
  `predicted` leaf selects included, and a target a limit names that the context does not carry), `stale` (a judged glucose fact whose reading is past its
  freshness bound, or a determination past the same bound, §3), `ahead_of_clock` (an anchor
  beyond the tolerance ahead of `now`, §5.4, named by the fact that holds it), `unrecognised`
  (a pump mode or a sensor state the engine has no member for, §3), `inexact` (a lower-bound
  or upper-bound `reservoir` reading that does not decide the comparison, or a window whose missing readings could
  change the answer, §3, windows) or `sensor_not_ok` (a judged glucose
  leaf whose sensor reports a state other than ok, named by `sensor_state`, §3). A bucket name the engine has no member for reads as an
  absent bucket (§4), so it is `absent`. `pump_suspended` is unknown by `pump` when its guard
  is false and by `state_spans` when its span starts beyond the tolerance ahead or was not read.
- A comparison whose limit names a fact (§3, a limit from a fact) is unknown when its own value or
  the fact is, by the union of both sides' facts: both when both are unknown.
- An `and` or `or` that is unknown is unknown by the union of its unknown children's sets: no
  child is false (`and`) or true (`or`), so each unknown child reaches it. One that is known
  names nothing, so an unknown leaf beside a false sibling of an `and`, or a true sibling of an
  `or`, is not named.
- `not` is unknown by its child's set; `sustained` over an unknown child by the child's set. A
  `sustained` run whose start is beyond the tolerance ahead is unknown by nothing: its start is
  the engine's own state, which `clock_anomaly` reports (§5.4), so the set can be empty.

So a fact is named exactly when, for some known values of the other unknown leaves, the root
would differ between that leaf true and false.

The replay path additionally force-evaluates **every leaf in isolation** to build the per-leaf
transition log; leaves are evaluated with the **rule-root context path**, not their tree path (irrelevant for stateless leaves;
containers are never force-evaluated). A leaf evaluation that throws is recorded `false`. A
leaf that turns unknown, or known again, is a transition in the log. On request replay also logs
the truth of **every node** as the root evaluation itself read it, by node ID (§2.2).

---

## 3. Leaf semantics

Shared comparison helper (`ComparisonOps.Compare(actual, op, threshold)`): operators are
`<` `<=` `>` `>=` `==` (§1.4). All comparisons below are non-strict/strict exactly as
written. Every operand below is present and valid (§1.4). The last column says when a leaf
is unknown (§2.4); a leaf is known in every other case, including the absent states it lists
as false or true.

| Kind | Payload | Inputs | Semantics | Unknown, and absence that is an answer |
|---|---|---|---|---|
| `threshold` | `operator`, `value` or `value_from` (a target only) | `LatestValue`, `SensorState`, and with `value_from` `TargetLow` or `TargetHigh` | `Compare(v, op, limit)` | the sensor not ok, `LatestValue` null, or the reading stale ⇒ **unknown**; a named target absent ⇒ **unknown** (`target_range`, `absent`) |
| `rate_of_change` | `operator`, `value` (mg/dL/min, signed: a fall is negative) | `TrendRate` (mg/dL/min, stored or derived, §4), `SensorState` | `Compare(TrendRate, op, value)` | the sensor not ok, `TrendRate` null, or the reading stale ⇒ **unknown** |
| `staleness` | `operator`, `minutes` | `LastReadingAt`, `LatestTimestamp`, the rule's `enabled_at`, now | `Compare(now − last, op, minutes)` (§1.3) | no reading history ⇒ measured from `enabled_at`, and **unknown** without it (below); only `LastReadingAt` null ⇒ elapsed = +∞: `>`/`>=` ⇒ true, others ⇒ false |
| `predicted` | `operator`, `value` or `value_from`, `within_minutes`, at most one of `curve`, `min_of`, `max_of` | `Predictions[]`, `PredictionCurves`, and what `value_from` names | true if **any** point of the selected series (below, forecast curves) with `OffsetMinutes <= within_minutes` satisfies `Compare(point.Mgdl, op, limit)`; points beyond horizon are skipped, not range-checked below. No selector reads `default`, which is `Predictions[]`, exactly as before selectors existed | a selected series that is empty or absent, every listed one for `min_of`/`max_of` ⇒ **unknown** (`predictions`, `absent`); with points present but none within the horizon or satisfying ⇒ false |
| `trend` | `bucket` (wire string) | `TrendBucket` (of the rate, else of the arrow, §4), `SensorState` | equality of wire forms (`rising_fast` … `falling_fast`, `unknown`) | the sensor not ok, `TrendBucket` null, a name the engine has no member for (§4), or the reading stale ⇒ **unknown** |
| `time_of_day` | `from`, `to` (`HH:mm` exact, invariant), `timezone` (IANA, nullable) | now | half-open `[from, to)` in resolved tz; `from > to` wraps midnight (`current >= from \|\| current < to`) | Tz resolution: the per-rule tz when set; else tenant tz (`TenantTimeZoneId`), unknown tenant tz ⇒ **UTC**; both absent ⇒ UTC; never unknown |
| `iob` | `operator`, `value` (units) | `IobUnits` | `Compare` | null ⇒ **unknown** |
| `cob` | `operator`, `value` (grams) | `CobGrams` | `Compare` | null ⇒ **unknown** |
| `reservoir` | `operator`, `value` (units) | `ReservoirUnits`, `ReservoirIsLowerBound`, `ReservoirIsUpperBound`, `ReservoirFloor` | `Compare`; a lower-bound reading `b` ("50+") means the reservoir holds at least `b`, so it decides a comparison only where every amount from `b` up gives the same answer; an upper-bound reading `b` (an estimate that left basal uncounted) means it holds at most `b` and at least the floor `f` the host sends (`ReservoirFloor`, zero when it sends none), so it decides only where every amount from `f` to `b` does (tables below) | null ⇒ **unknown**; a lower-bound or upper-bound reading that does not decide the comparison ⇒ **unknown** |
| `site_age` | `operator`, `minutes` | `LastSiteChangeAt`, now | `Compare(now − anchor, op, minutes)` | null ⇒ **unknown** |
| `sensor_age` | `operator`, `minutes` | `LastSensorStartAt`, now | `Compare(now − anchor, op, minutes)` | null ⇒ **unknown** |
| `alert_state` | `alert_id` (Guid), `state`, `for_minutes?` | `ActiveAlerts[alert_id]`, now | `firing`: snapshot.State == "firing" (ci). `delivered`: State == "firing" **and** DeliveredAt non-null (§4). `unacknowledged`: State == "firing" **and** AcknowledgedAt null. `acknowledged`: AcknowledgedAt non-null (State irrelevant). Then if `for_minutes` set: elapsed since anchor `>= for_minutes`; anchor = AcknowledgedAt for `acknowledged`, DeliveredAt for `delivered`, UnacknowledgedSince for `unacknowledged` when present (§6.5.8), TriggeredAt otherwise | no snapshot for id ⇒ false (the other alert is not firing), unless `ActiveAlertsUnknown` ⇒ **unknown** (§4, unread facts) |
| `loop_stale` | `operator`, `minutes` | `LastApsCycleAt`, `HasEverApsCycled`, now | `Compare(now − cycle, op, minutes)` | `HasEverApsCycled` false ⇒ **unknown**; `LastApsCycleAt` null ⇒ **unknown** (no infinity convention here) |
| `loop_enaction_stale` | `operator`, `minutes` | `LastApsEnactedAt`, now | same as `loop_stale` against the enacted timestamp | `LastApsEnactedAt` null ⇒ **unknown**; no `HasEverApsCycled` guard, since the enacted timestamp is the last enactment ever, not one within a look-back |
| `pump_suspended` | `is_active`, `for_minutes?` | `ActivePumpSuspension`, `ActivePumpSuspensionUnknown`, `HasEverPumpSnapshot`, now | `(suspension != null) == is_active`; then if `for_minutes` set **and** `is_active` true: `now − StartedAt >= for_minutes`; `for_minutes` with `is_active:false` is a no-op (true) | `HasEverPumpSnapshot` false ⇒ **unknown** (`pump`); no suspension and `ActivePumpSuspensionUnknown` ⇒ **unknown** (`state_spans`, `absent`) |
| `pump_battery` | `operator`, `value` (%) | `PumpBatteryPercent`, `HasEverPumpSnapshot` | `Compare` | guard false ⇒ **unknown**; percent null ⇒ **unknown** |
| `temp_basal` | `metric` (`rate`\|`percent_of_scheduled`), `operator`, `value` | `ActiveTempBasal`, `ActiveTempBasalUnknown` | `rate`: compare `Rate` (U/hr). `percent_of_scheduled`: compare `Rate / ScheduledRate * 100` (decimal division) | no active temp ⇒ false (**no** HasEver guard, by design: no temp is the state, for `rate` too), unless `ActiveTempBasalUnknown` ⇒ **unknown** (`insulin`, `absent`) for either metric (§4); `percent_of_scheduled` with `ScheduledRate` null or 0, or a percentage that overflows ⇒ **unknown** |
| `uploader_battery` | `operator`, `value` (%) | `UploaderBatteryPercent`, `HasEverUploaderSnapshot` | `Compare` | guard false ⇒ **unknown**; percent null ⇒ **unknown** |
| `transmitter_battery` | `metric` (`voltage_a`\|`voltage_b`\|`resistance`\|`days`), `operator`, `value` | `TransmitterVoltageA`, `TransmitterVoltageB`, `TransmitterResistance`, `TransmitterDays` | `Compare` against the metric's reading, unscaled as the transmitter reports it | reading null ⇒ **unknown** (**no** HasEver guard) |
| `override_active` | `is_active`, `for_minutes?` | `ActiveOverride`, `ActiveOverrideUnknown`, now | same shape as `pump_suspended` | **no** HasEver guard (absence of override is legitimate); no override and `ActiveOverrideUnknown` ⇒ **unknown** (`state_spans`, `absent`) |
| `sensitivity_ratio` | `operator`, `value` | `SensitivityRatio`, `HasEverApsSensitivity` | `Compare` | guard false ⇒ **unknown**; ratio null ⇒ **unknown** |
| `do_not_disturb` | `is_active`, `for_minutes?` | `ActiveDoNotDisturb`, `ActiveDoNotDisturbUnknown`, now | same shape as `pump_suspended` (anchor `StartedAt`); `for_minutes` no-op on the inactive side | no guard; snapshot null = DND off, unless `ActiveDoNotDisturbUnknown` ⇒ **unknown** (`do_not_disturb`, `absent`) |
| `glucose_bucket` | `buckets: [..]` | `GlucoseBucket`, `SensorState` | set membership | the sensor not ok, bucket null, a name the engine has no member for (§4), or the reading stale ⇒ **unknown** |
| `time_since_last_carb` | `operator` (enum), `minutes` | `LastCarbAt`, `LastCarbUnknown`, now | `Compare(now − anchor, op, minutes)`; **null anchor ⇒ elapsed = +∞** (so `>`/`>=` fire on cold start; intentional, opposite of loop_stale) | `==` against +∞ ⇒ false; no anchor and `LastCarbUnknown` ⇒ **unknown** (`carbs`, absent; §4, unread facts), otherwise never unknown |
| `time_since_last_bolus` | same | `LastBolusAt`, `LastBolusUnknown` | same | same, with `LastBolusUnknown` (`insulin`, absent) |
| `time_since_last_fluid` | same | `LastFluidAt` (the newest fluid intake with a volume) | `Compare(now − anchor, op, minutes)`; **null anchor ⇒ unknown** (`fluid`, absent), unlike carbs and boluses: a loop records every carb and bolus it acts on, so none recorded means none, but fluid is only what a person logs, so none recorded says nothing about drinking | `==` against the anchor as for carbs; unknown without one |
| `day_of_week` | `days: [..]` (`AlertWeekday` names) | `TenantTimeZoneId`, now | local `now.DayOfWeek ∈ days` | tenant tz null/unknown ⇒ UTC; never unknown |
| `pump_state` | `mode`, `is_active`, `for_minutes?` | `ActivePumpModes`, `ActivePumpModesUnknown` | `is_active:false`: true whenever no active span is of `mode` (**including no active span**). `is_active:true`: a span of `mode` must be active; `for_minutes` anchors at its `StartedAt` (`>=`) | no guard; no active span is an answer; with no span of `mode` and `ActivePumpModesUnknown` ⇒ **unknown** (`state_spans`, `absent`); with no span of `mode` and the modes read, an active span whose mode is a name the engine has no member for (§4) is unknown wherever the answer depends on it (table below) |
| `state_span_active` | `category`, `state?`, `is_active`, `for_minutes?` | `ActiveStateSpans[(category, state)]`, `ActiveStateSpansUnknown` | `is_active:false`: true iff no snapshot under the exact `(category, state)` key (null state = "any of category": the enricher loads that key shape). `is_active:true`: snapshot must exist; `for_minutes` anchors at `StartedAt` | no guard; no snapshot under the key and the key in `ActiveStateSpansUnknown` ⇒ **unknown** (`state_spans`, `absent`), a key with a null state there covering every state of its category; the same for the exact key in `OverrunStateSpans`; a span of a category the engine has no member for (§4) is not in the lookup. What the host counts as active or overrun is below |
| `sensor_state` | `states: [..]` (`SensorState` names), `for_minutes?` | `SensorState`, `LatestValue`, now | the state at `now` (§4: none once its `until` has passed) is one of `states`; then if `for_minutes` set: `now − Since >= for_minutes` | no state and `LatestValue` present: **false** when every listed state is `no_value` (a reading with a value is not `no_value`), else **unknown** (a state no source reported may hold); no state and no value ⇒ **unknown**; a name the engine has no member for ⇒ **unknown**; `for_minutes` set and `Since` null ⇒ **unknown**; a state not listed ⇒ false. Not gated by the sensor's state: it reads it |
| `eventual_glucose` | `operator`, `value` (mg/dL) or `value_from` | `ApsDetermination.EventualMgdl`, `ApsDetermination.At`, now, and what `value_from` names | `Compare` | no determination, or one without the value ⇒ **unknown** (`absent`); older than the rule's glucose freshness bound ⇒ **unknown** (`stale`, below) |
| `carbs_required` | `operator`, `value` (grams) | `ApsDetermination.CarbsRequiredGrams`, `ApsDetermination.At`, now | `Compare` | as `eventual_glucose` |
| `glucose_change` | `operator`, `value` (mg/dL, signed), `window_minutes` | `GlucoseSeries`, `LatestValue`, `LatestTimestamp`, `SensorState` | `Compare(newest − oldest in the window, op, value)` (below, windows) | as `threshold`, by `glucose` and `sensor_state`; then by `glucose_series`: no reading at `LatestTimestamp` in the series, or fewer than two in the window ⇒ **unknown** (`absent`); a window that starts late ⇒ **unknown** (`inexact`) |
| `glucose_extreme` | `of` (`min`\|`max`), `operator`, `value` (mg/dL), `window_minutes` | as `glucose_change` | `Compare` of the lowest or highest reading in the window | as `glucose_change` for the reading and the series; a hole that could hide a reading that changes the answer ⇒ **unknown** (`glucose_series`, `inexact`) |
| `glucose_count` | `reading` (`{operator, value}`, mg/dL), `window_minutes`, exactly one of `count` (`{operator, value}`, readings) and `percent` (`{operator, value}`, 0 to 100) | as `glucose_change` | `Compare` of how many readings in the window meet `reading`, or what percent of them do | as `glucose_extreme` |
| `tracker_age` | `tracker_definition_id` (Guid), `operator`, `minutes` | `ActiveTrackers[tracker_definition_id]`, now | `Compare(now − reference, op, minutes)`; reference is the active instance's start (Duration) or scheduled time (Event), resolved by the enricher; elapsed is **negative before a scheduled event**, while a Duration start ahead of `now` follows §5.4, so negative `minutes` with `>=` means "within N minutes before the event". For a **Duration** instance, a threshold that already held when the instance was recorded is **false** for that instance: with `>=` when `reference + minutes <= RecordedAt`, with `>` when `reference + minutes < RecordedAt`. So a run entered after the fact does not alert for what it has passed, and a later threshold fires as usual | no active instance for the definition ⇒ **false**: a tracker that isn't running has no age (deliberately opposite to `time_since_last_*` cold-start infinity), unless `ActiveTrackersUnknown` ⇒ **unknown** (§4, unread facts). `RecordedAt` null, an **Event** instance (`Scheduled`), or `<`/`<=`/`==` ⇒ nothing is held back. A **Duration** start beyond the clock tolerance ahead ⇒ **unknown** (§5.4), held back or not: the clock rule comes first, since a threshold measured from a start that has not happened yet is not known to have held |

`sleep_session_active` (`is_active`; `SleepSessionActive`, `SleepSessionUnknown`; true while the
flag equals `is_active`): no session is the state, unless `SleepSessionUnknown` ⇒ **unknown**
(`sleep`, `absent`).

**What an open state span means.** The engine takes a span in `ActiveStateSpans` as active; the host
decides which ones are, at `now`, and in replay at the past instant (`IStateSpanRepository.GetActiveAtAsync`).
A span is active from its start until its end, however long that is, and one stored with no end is
active until something ends it. For `Exercise` and `PumpConnectivity` a span with no end is active for
24 hours at most, its longest run (`StateSpanLongestRun`), and unknown after that, as set out under the
table. By category:

| Category | With no end stored |
|---|---|
| `TemporaryTarget` | A cancel is stored as a span with no end, and is never active. A target is active until its own end or the start of the next target or cancel, whichever is first, whoever uploaded that one (`TemporaryTargetRuns`). A cancel at the target's own start does not end it, as in Nightscout. `state: "Cancelled"` therefore never matches: `is_active:true` is always false and `is_active:false` always true. |
| `Override` | Active until its end, a person or the uploader ends it, or the next override starts. An indefinite override may last weeks. |
| `Illness`, `Travel` | Active until a person or the uploader ends it. An illness may last weeks. |
| `Exercise` | A new activity or treatment sent with no duration is stored as ended at its start, so it is never active. An activity edit with no duration leaves a running exercise running, and so does an activity upload over a row that is not known to be the uploader's own. A span another source leaves open, such as a pump's exercise mode, is active until it is ended, for its longest run at most. An upload with no end keeps an end that is stored, which can be one a person set. |
| `PumpConnectivity` | Active until the source sends its end, for its longest run at most. Glooko's length of 0 is an end at the start; no length is no end, and keeps an end that is stored. |
| `LoopSuspension` | Active until its end. A loop disabled with no end stays disabled until the next running mode arrives, whoever uploaded it, which may be weeks later. |
| `DataExclusion`, `Motion` | Active until its end; a motion state also ends where the next one starts. |
| `Profile` | Not read from state spans: the profile activation in force at `now`. |

A rule with `is_active:false` becomes true at the end of the span, so for a temporary target it becomes
true at the cancel.

**The longest run of an open span.** Some sources never send the end of an exercise or of a connection
problem, so past the longest run nobody knows whether the span still runs. The host then sends no span
and lists the key in `OverrunStateSpans` (`IStateSpanRepository.IsOverrunAtAsync`):

- Up to and including 24 hours after its start an open span is active; later it is unknown, not over.
- A span of the category that started after the open one, in any state, clears it, also when that later
  span has ended: the key is then not active, or active by the later span.
- With several spans active at once, for example open exercises of several sources, the one that started
  last answers, and `for_minutes` counts from its start. An open span past its longest run is left out,
  so it never hides one that still runs.
- A span with no end does not meet a `for_minutes` of 24 hours or more on these two categories: the
  leaf goes from false to unknown. At exactly 24 hours it is met for one instant, which the sweep does
  not evaluate but replay does (§8). A span with a stored end can meet it.

From the longest run on, `on_unknown` decides for a rule that the span makes unknown (§6.4). Under
`hold` an open alert is held and closes at the 24-hour hold bound, unless the state is known again
before. A rule that joins the span with a condition that is often false, such as low glucose, is known
to be false in between, which ends each hold: under `hold` it opens no alert and never reaches the bound.
So the backend does not wait for the bound to tell the person (§6.4, a state past its longest run).

The chart, Loop Analysis and the reports end an open span at the same longest run.

**Forecast curves.** The context carries forecast series by name (`ForecastCurve`, §1.1):
`default` and the oref curves `iob`, `cob`, `uam` and `zt`. `default` is whatever series the host
has always sent as `Predictions[]`; it is not a curve of its own, and for an oref uploader it is
usually the `iob` curve (§4). A `predicted` leaf reads one selection:

- **No selector** reads `default`, and evaluates exactly as `predicted` did before selectors
  existed, for any context: named curves never reach it.
- **`curve`** reads that one series as `predicted` reads `default`.
- **`min_of`** and **`max_of`** (a list of at least one name, in any order, a repeat allowed) read
  a combined series over the listed series that were sent. It has a point at an offset only where
  **every** one of them has a point at
  exactly that offset, and its value there is the lowest (`min_of`) or highest (`max_of`) of their
  points at that offset. An offset where one of them has ended has no combined point: the
  lowest of the listed curves is not known there, and a value from the curves that remain would be
  the extreme of fewer curves than the rule names, so a rule could fire on a combination that does
  not exist. Offsets within the horizon where the series do not meet give no point, so the leaf is
  false, as for points beyond the horizon. oref shortens its curves, so a host that sends them must
  undo that first (§4, forecast series); the engine does not extend a curve.
- **An absent series.** A series that is empty or that the host did not send is one the loop left
  out: oref sends a COB curve only with carbs on board and a UAM curve only while it sees an
  unannounced rise, so without them its other curves are its whole forecast. `min_of` and `max_of`
  leave such a series out and read the listed series that were sent, so a rule over the IOB and COB
  curves works with no carbs on board. When none of the listed series was sent, or the one series
  that `curve` or no selector reads was not, the leaf is **unknown** by `predictions`, reason
  `absent`: the rule holds and waits (§6.4), it does not read as false.
- The clear margin (below) moves the limit for every point of the selected series, combined or
  not.

**A limit from a fact.** `threshold`, `predicted` and `eventual_glucose` compare a value in mg/dL,
so their limit may name a fact in place of a number: exactly one of `value` (a number, as always)
and `value_from`, `{"fact": <fact>, "offset"?: <number>}`. Both, or neither, cannot be evaluated
(`limit_conflict`, `field_missing`, §1.4). No other kind has the member: on one it is an
`unknown_field`. The facts (`AlertLimitFact`, §1.1) are:

- `latest_glucose`: the newest reading, read exactly as `threshold` reads it, by the same function:
  unknown while the sensor is not ok (`sensor_state`), absent, stale or ahead of the clock
  (`glucose`). A `threshold` cannot name it (`self_reference`): its reading against itself plus a
  constant gives the same answer whatever the reading.
- `target_low` and `target_high`: the ends of the profile's target range in effect at `now`
  (`TargetLow`, `TargetHigh`, §4). Absent is **unknown** by `target_range`, reason `absent`. There is
  no default target.

The **effective limit** is the fact's value plus `offset`: a decimal in mg/dL, `0` when absent,
negative allowed, read as `value` is (else `invalid_field`) and never more than 1000 either side of
`0` (`offset_out_of_range`). A sum outside the decimal range, which only a fact value no host sends
can produce, is unknown by the fact, `absent`. The leaf compares against the effective limit as it
compares against a literal one, and is **unknown when either side is**: its own value (the reading,
the series, the determination) or the fact. It is then unknown by every side that is unknown (§2.4),
so a stale reading under a missing target names both. With `latest_glucose`, `predicted` and
`eventual_glucose` read `glucose` and `sensor_state` too, and `predicted` goes unknown when the
reading goes stale (§5.3). A `predicted` leaf against `latest_glucose` compares the newest reading
with a forecast that can be one loop cycle older than it: a reading arrives before the loop's cycle
on it, and forecasts carry no freshness judgment of their own (above, `predicted` is not judged).

This fails in a stated direction: a rule against a target the profile does not have waits (§6.4) and
says why; it never compares against a guess. The clear margin (below) moves the effective limit as it
moves a literal one, with the same validation and polarity. A `threshold` or `predicted` against a
target knows no start (table below): the target can change at a schedule boundary after the reading.
So a `sustained` over one starts its run at the evaluation that first finds it true, not at the
reading's timestamp as over a literal, and completes later by the time the reading took to arrive.

**Met by.** An evaluation reports, beside its root, what each `predicted`, `eventual_glucose` and
`carbs_required` leaf, and each `threshold` whose limit names a fact, of the body that is **true** and
under an even number of `not`s met its comparison with (`met_by`, by leaf id,
§2.2, with the leaf's kind). A leaf whose limit names a fact adds the limit it compared against
(`limit`, the effective limit, widened while open as below), the fact (`limit_fact`) and the rule's
offset to it (`limit_offset`, absent when `0`), so an alert can name the limit first and its source
second: "limit 70 mg/dL (target low minus 10 mg/dL)", never "target low (70)", which would give the
limit as the fact's own value. A literal limit adds none of them, so its entry is as it always was. For `predicted` it is the selected series' name, the point's offset in minutes and its value:
the **first** point, in offset order, that satisfies the comparison (of two points at one offset,
the one sent first), and for `min_of`/`max_of` the curve that supplied the extreme there (of equal
values, the first listed). For the determination leaves it is the value compared, with no curve or
offset. A leaf under an odd number of `not`s is true where it argues against the rule, so it is not
reported. A reported leaf is reported whatever the root's truth. A leaf that is false or unknown
reports nothing, and a body with no such true leaf has no `met_by` member. While the excursion is
open a margined leaf reads its widened limit (§3, clear margin), and so does its `met_by`; the
evaluation that opens an excursion reads the plain limit, and only an opening's `met_by` reaches an
alert's payload, so an alert never names a point that met only the widened limit. The backend stores
the opening's `met_by` with the alert's instance (`alert_instances.met_by`) as it raises it, and every
send of the alert, a late or repeated one included, and the web app's alert lists read it from there. An
evaluation that dies before it raised the instance stores none, and its late dispatch says none. It is reported whether or not the leaf log is
requested, so a host that asks for no leaves (`include_leaves: false`) still has it.

**The loop's determination.** `eventual_glucose` and `carbs_required` read the newest
determination of the user's loop (`ApsDetermination`, §4): when it was made and the eventual
glucose and the carbohydrate it reported. It is judged for freshness by the rule's glucose
freshness bound, the one mechanism that judges a reading (below): the determination is **stale**
when `now - At > bound`, compared as exact durations, so one exactly `bound` old is fresh. `At`
follows §5.4: more than 5 minutes after `now`, the determination is not known to be fresh
(`ahead_of_clock`). A determination with no value for the leaf is `absent` before its age is read.
These leaves are not gated by the sensor's state: the loop decides what it builds on, as for
`predicted`. The host's rule for what it sends is in §4.

`pump_state` over the set of active pump modes, for a leaf naming mode `X`. Pump-mode spans
overlap (a suspension runs on top of an automatic or manual span), so the context carries every
active span, and the leaf reads only the entry for `X`: another mode's span never hides it, and
two leaves naming different modes in one tree each read their own. Of two entries for `X`, the
leaf reads the one with the later start, so a repeat never makes `for_minutes` hold sooner. An
unrecognised mode is one the engine has no member for (§4). It is not `X`, but a host newer than
the engine may call by that name what the leaf names, so with no entry for `X` the pump may or
may not be in `X`, and the leaf is unknown wherever the answer differs between the two. The
unrecognised entries matter only then: an entry for `X` decides the leaf alone. `for_minutes` on
the inactive side is a no-op as for every span leaf. On the active side with `for_minutes`, no
span of `X` that has lasted that long gives false, so with only unrecognised entries the leaf is
false until the earliest of them has lasted `for_minutes` and unknown from then on (§5.3 reports
that instant). The empty set is the "no active state" rows.

| Active modes | `is_active` | no `for_minutes` | `for_minutes` not yet held | `for_minutes` held |
|---|---|---|---|---|
| none | true | false | false | false |
| none | false | true | true | true |
| `X`, with or without other modes | true | true | false | true |
| `X`, with or without other modes | false | false | false | false |
| only other known modes | true | false | false | false |
| only other known modes | false | true | true | true |
| no `X`, an unrecognised mode (with or without other known modes) | true | unknown | false | unknown |
| no `X`, an unrecognised mode (with or without other known modes) | false | unknown | unknown | unknown |

**Glucose freshness.** `threshold`, `rate_of_change`, `trend`, `glucose_bucket` and the windowed
leaves (below, windows) read their glucose fact only while the reading it came from is fresh. A reading's age runs from its
**arrival**, `LatestReceivedAt` (§4), or from `LatestTimestamp` when the context has no
arrival. The reading is **stale** at `now` when `now - arrival > bound`, compared as exact
durations: a reading exactly `bound` old is fresh, and one a tick older is stale. So a reading
that arrives late, from a connector that delivers readings 20 minutes after they were taken, is
fresh when it arrives and goes stale one bound later, and a real outage reads unknown one bound
after the last arrival. A stale reading's facts are unknown to these leaves, as an absent
one is. `bound` is the rule's `glucose_freshness_minutes`, a whole number of minutes from 1 to
1440, or **12 minutes** when the rule has none; any other value is an error in the `evaluate`
and `replay` envelopes. An evaluation with no rule (`evaluate_node`, the snooze) uses 12
minutes. With neither time the reading has no age and is not judged: the leaves read the facts
as they are, which a host sends only with a reading time. An arrival after `now` is fresh. A
timestamp the age runs from follows §5.4: more than 5 minutes after `now`, the reading is not
known to be fresh.

The default suits a source that sends a reading every 5 minutes: a reading is fresh until the
next is due, with room for one late arrival. On a slower source the default runs out between two
readings that arrive on time, so every reading interval has an instant where the glucose
leaves read unknown. Under `hold` that changes nothing (§5.1), but a rule whose `on_unknown` is
`met` or `not_met` reads it as a known value: `not_met` moves an open excursion into hysteresis,
and closes it, once per reading interval, and `met` opens one on data with no fault. Such a rule
on a source slower than 5 minutes needs its own `glucose_freshness_minutes`, at least the
interval between readings plus the delay a reading can arrive with.

**Sensor state.** `threshold`, `rate_of_change`, `trend` and `glucose_bucket` read the
sensor's state (`SensorState`, §4) before they read the reading. While the state is
`warming_up`, `calibration_needed`, `error`, `expired`, `no_value`, or a name the engine has no
member for, each of them is **unknown**, whatever value the reading has and however fresh it is:
by `sensor_state` with reason `sensor_not_ok`, or `unrecognised` for a name the engine does not
know (§4). With the state absent or `ok` they read exactly as they would with no such member: a
host that knows nothing of the sensor changes nothing. So under `hold` (§6.4) a low `threshold`
rule holds while the sensor warms up rather than firing on a warm-up value, an excursion open
when the sensor went into error stays open and does not close on a false value, and the 24-hour
hold bound applies unchanged. The first evaluation with the state ok or absent decides. Unlike a
stale reading, a state that is not ok makes the leaf unknown at once, with no bound to wait for.

This fails in a stated direction. A glucose leaf made unknown wrongly is a silent rule: the
person believes a low alarm is watching. So the engine reads only the state the host sends, and
the host sends only one that a source states outright, that is current and that describes
the newest reading's own source (§4); with doubt, the
state is absent and the leaves read as they always have.

`predicted` is not gated. Its points are a forecast the host fetched, not facts of the reading
(below), and an AID system that forecasts handles its own sensor's state; the forecast's source
decides what it builds on. `staleness` and `signal_loss` are not gated either: they say that
data stopped, and readings that arrive with no value do not restart them (§4, the newest
reading).

**No reading ever.** `staleness` and `signal_loss` measure the time since data stopped. With
no reading history at all (both `LastReadingAt` and `LatestTimestamp` null), data stopped when
the rule was last enabled: the rule's `enabled_at`, an instant the host sends beside
`on_unknown`. The leaf then measures `now - enabled_at` as it measures a reading's age:
`signal_loss` is true once `now - enabled_at >= timeout_minutes`, and `staleness` compares
`now - enabled_at` with its operator and value. So a sensor that never sends a reading is noticed
one bound after the rule is enabled. The leaf is known from `enabled_at` on, and a comparison that
holds while the elapsed time is short holds from the start: `staleness` `<` and `<=` are true from
`enabled_at` until the bound, as is `not(signal_loss)`. An `enabled_at` after `now` is an anchor
ahead of the clock, as a reading timestamped after `now` is (§5.4): up to 5 minutes ahead it has
passed no time, and further ahead the leaf is unknown. With no `enabled_at` either (a host that does not send it, a rule stored before the host
recorded it) the leaf is **unknown**. Any reading history decides as it always has, and
`enabled_at` is not read. An evaluation with no rule has no `enabled_at`, so these leaves read
unknown there without a reading: `evaluate_node`, which the backend uses for the snooze and for
the sweep's periodic auto-resolve (§6.1, §7 step 5), unlike the auto-resolve inside `evaluate`,
which reads the rule's `enabled_at`. The leaves stay ordinary leaves: under `not`, `sustained`
and composites they follow from this with no special case.

`staleness` and `signal_loss` are not judged: they say that data stopped, so they read an old
reading as they always have. So `or(signal_loss, threshold below 70)` stays true through an
outage once the signal is lost (Kleene `or`, §2.4), and opens.

`predicted` is not judged either. Its points are not facts of the reading: the host fetches
them when it evaluates and gives each an offset from `now` (§4), so the reading's age says nothing
about theirs. How old a forecast
the host sends is the host's choice: the backend's device-status source sends none older than
its recency limit, and its own forecast (`PredictionService`) starts at the current time from the
newest reading that measured glucose, so an error code or a reading marked invalid after it does not
stop it. With a primary CGM, that is the newest one of the CGM the context reads (§4). It gives none
when that reading arrived more than 12 minutes ago or was measured more than 30 minutes ago, whatever `glucose_freshness_minutes` the rule has.

Under `hold` (§6.4) a rule with a stale fact opens nothing, an excursion open when the reading
went stale stays open and does not enter hysteresis, a `sustained` timer over a stale leaf is
neither set nor cleared, and the first fresh reading decides. Under `not_met` a stale fact is a
known false: an open excursion goes through hysteresis during the outage and closes as on a false
reading. Under `met` it is a known true.

A **lower-bound** `reservoir` reading `b` (`ReservoirIsLowerBound`, "50+") is read exactly:
the reservoir holds at least `b`.

| Operator | true when | false when | unknown otherwise |
|---|---|---|---|
| `>` | `b > value` | never | `b <= value` |
| `>=` | `b >= value` | never | `b < value` |
| `<` | never | `b >= value` | `b < value` |
| `<=` | never | `b > value` | `b <= value` |
| `==` | never | `b > value` | `b <= value` |

An **upper-bound** `reservoir` reading `b` (`ReservoirIsUpperBound`) is read exactly: the
reservoir holds at most `b`. The host sets it when time with no basal schedule depleted nothing.
With it the host may send a floor `f` (`ReservoirFloor`): `b` less the most basal that could have run in
that time, the most basal rate known times the uncounted time. The reservoir then holds an amount from
`f` to `b`. With no floor, `f` is 0, and a floor above `b` or below 0 is read as `b` or 0. A floor
without the upper-bound flag is ignored. A host that sends both bounds is read as the lower bound.

| Operator | true when | false when | unknown otherwise |
|---|---|---|---|
| `>` | `f > value` | `b <= value` | `f <= value < b` |
| `>=` | `f >= value` | `b < value` | `f < value <= b` |
| `<` | `b < value` | `f >= value` | `f < value <= b` |
| `<=` | `b <= value` | `f > value` | `f <= value < b` |
| `==` | `f = b = value` | `value < f` or `value > b` | `f <= value <= b`, except `f = b = value` |

`composite` / `not` / `sustained` (containers):

- **`composite`** — `{operator, conditions[]}`, `and` or `or` over at least one child.
  Evaluates every child (§2.4) and combines them in Kleene's logic.
- **`not`** — `{child}`. Inverts the child; unknown stays unknown.
- **`sustained`** — `{minutes, child}`, `minutes > 0`. Each `sustained` node keeps, under
  the `(rule_id, path)` of the node itself (not its child), one of: a **run** with the
  instant it started, a **not-true** instant (an evaluation that found the child false), or
  nothing. The **not-true lease** is 5 minutes (`NOT_TRUE_LEASE`): a recorded not-true
  instant stands for every evaluation that finds the child false less than 5 minutes after
  it, so a child that stays false writes its state at most once every 5 minutes. Each
  evaluation evaluates the child first (path-extended), then:
  - child false ⇒ the node has no run. Its not-true instant becomes `now` when the node had
    a run (the run ends here, whatever the age of any earlier record, so the bound is exact
    right after a run), had nothing (a path's first false evaluation records, or it would
    never have a bound), or had a not-true instant 5 minutes or more before `now`. A not-true
    instant less than 5 minutes before `now`, or after it (a clock that went back), stays as
    it is. Return false;
  - child unknown ⇒ return **unknown** and leave the node as it is: a run is not broken by
    not knowing, not started by it, and the not-true instant does not move. An unknown
    evaluation is not a not-true one;
  - child true, no run ⇒ **start** a run at `min(max(since, bound), now)`, where `since` is
    the instant the child reports it has held since (table below) or `now` when it reports
    none, and `bound` is `min(now, not-true instant + 5 minutes)`: every false evaluation the
    lease did not record lies in that window, so the bound is never earlier than the last
    evaluation that found the child false, and is later than it by at most the lease. With
    neither a run nor a not-true instant, `bound` is the rule's `enabled_at` when the rule has
    no state but a hold (no run or not-true instant at any path, and no tracker state or one
    that records only a hold: idle, never opened, not awaiting re-arm, with a `HeldSince`, §6.4;
    so every evaluation before this one was held, or there was none) and the host sends one,
    and `now` otherwise. A host that recorded state before not-true instants existed holds runs
    only, so a path with no run reads as `now` there, never as `enabled_at`; the one exception
    is a rule enabled before then whose every evaluation was held, which reads as on its first
    evaluation, bounded by `enabled_at` although an earlier evaluation may have found a
    `sustained` child false. So does a rule whose stored state never opened and is held now,
    since a host that does not store `LastExcursion` restores every idle state with ordinal 0.
    Then go on as for a run;
  - child true, a run ⇒ return `now − start >= minutes` (§1.3), with
    `start` ahead of `now` read by §5.4: within 5 minutes it is zero elapsed, beyond that the
    node is **unknown** and the run is kept. A run started on this evaluation from an
    instant long enough ago holds on this evaluation.
  - So a run never starts after `now`, never before the last evaluation that found its child
    false and whose state was recorded, and never before the earlier of `now` and the instant
    its child says it began to hold: the node is never true unless its child has held, by
    every evaluation that found it false and whose state was recorded, and by its own report,
    for `minutes`. A start can be up to the lease later than that, never earlier.
  - What that leaves out. An unknown evaluation does not move the bound, so a start can come
    before an evaluation that could not read the child. A host that evaluates and then does
    not persist the returned `not_true` and `timer_ops` (a write it drops because the rule
    changed under it, a crash before the write) leaves a bound that can be earlier than that
    evaluation. An image that does not know not-true instants evaluates without recording
    them at all; the host's raise of §7 covers its evaluations.

**Windows.** `glucose_change`, `glucose_count` and `glucose_extreme` read the recent readings
(`GlucoseSeries`, §4) in a window of `window_minutes` (a whole number from 5 to 180) that **ends at
the newest reading**: the readings from `LatestTimestamp − window_minutes` to `LatestTimestamp`,
both ends included, compared as exact durations. The window does not move between readings, so these
leaves are not wall-clock (§5.1). Each is judged as `threshold` is: the sensor's state first, then the
newest reading's value and its freshness, so an absent or stale reading is unknown by `glucose` and a
state that is not ok by `sensor_state`. Then:

- The series must hold a reading at exactly `LatestTimestamp`. A series without one (another stream's
  readings, or none) is unknown by `glucose_series`, `absent`.
- A **hole** is a stretch of the window with no reading that is longer than the rule's glucose
  freshness bound (above): from the window's opening to its oldest reading (the window **starts
  late**), or between two readings in a row. A stretch exactly the bound long is not a hole.
- `glucose_change` compares the newest reading less the oldest reading in the window, in mg/dL,
  signed: `{operator: "<=", value: -30, window_minutes: 15}` is a fall of at least 30 in 15 minutes.
  Fewer than two readings in the window is unknown by `glucose_series`, `absent`. A window that
  starts late would measure a shorter time than the rule names, so it is unknown by `glucose_series`,
  `inexact`, whatever the readings. A hole between readings does not change the answer.
- `glucose_extreme` compares the lowest (`of: min`) or highest (`of: max`) reading in the window.
  With a hole, a missing reading could be lower than the lowest read or higher than the highest, so
  the extreme read is a bound: the leaf is true or false only where every value past it gives the
  same answer (`max > 250` with a 260 read is true; `max < 250` with a 240 read is unknown), and
  otherwise unknown by `glucose_series`, `inexact`.
- `glucose_count` counts the readings in the window that meet `reading` (`{operator, value}`,
  mg/dL), and compares the count with `count` (`{operator, value}`, a whole number from 0), or the
  percent of the window's readings that meet it with `percent` (`{operator, value}`, 0 to 100).
  Exactly one of `count` and `percent` is present. With a hole, any number of readings of either kind
  could be missing: the count read is a lower bound, decided as `glucose_extreme`'s highest reading
  is, and the percent could be any from 0 to 100, so it is known only where every percent gives the
  same answer. Otherwise it is unknown by `glucose_series`, `inexact`.

A windowed leaf reports no met point (above, met by). Its truth holds since `LatestTimestamp`, as
`threshold`'s does (`sustained`, below).

**Scope class.** The scope class of a rule (`low`, `high`, `composite` or
`undirected`, which a scoped Do Not Disturb of lows or highs reads) takes a side from each leaf that
points one way, and `threshold`'s `<` `<=` and `>` `>=` are the model. A `glucose_extreme` is a low
for `of: min` with `<` or `<=`, and a high for `of: max` with `>` or `>=`. Every other pairing, such
as `min` with `>` or `max` with `<`, says the window stayed in range and has no side, as `==` has
none. A `glucose_count` takes the side of its `reading` operator, whether it tallies a `count` or a
`percent`, and none when its tally holds at zero (no reading below 70 is no low). A `predicted` against a number or a target takes the side of its operator.

A `rate_of_change` and a `predicted` whose limit names `latest_glucose` take the side of their operator
too, although they say how glucose moves; a `glucose_change`, an `eventual_glucose` and every other
kind has none.

A mute of one side silences only a rule that needs a level of that side. So a rule that can hold while
glucose is at no low and no high is `undirected`, whatever else is in it: a fast fall can start at 250,
and a signal loss says nothing about glucose, so a mute that silenced them for the "below 70" beside
them would fail unsafe. A level is needed by a leaf above that says where glucose is and has a side
(a `glucose_bucket` only when every bucket in it has a side), by an `and` with one child that needs one,
by an `or` whose every child does, and by a `sustained` whose child does. A leaf with a side under a
`not` makes the rule `undirected`, as for every other kind.

**What a rule alerts on.** An `undirected` rule can still alert on a low: "below 70, or down more than
30 in 15 minutes". Beside the class the engine lists what the rule has conditions on (`alerts_on`),
from each leaf: `low` and `high` from a leaf that says where glucose is, `fall` and `rise` from one that
says how it moves, a `trend` among them. Under an odd number of `not`s a leaf counts as what it says the
other way round: "not above 70" is "70 or below" and alerts on a `low`, and "not in range" alerts on both. That side
does not count where a condition that must hold beside it, on the same quantity (current glucose, the
same forecast curve, the rate, or the change over the same window), rules it out: "above 180 and not above 250" alerts on
a `high` only, and "not above 180 and not below 70" on nothing. A lower bound rules a low out from 70 mg/dL
or a target up, and an upper bound a high from 180 mg/dL or a target down. A window that says every reading in
it is past a limit bounds the current one too. A forecast condition rules out a side only up to its own horizon. The backend reads this, not the class:

- a rule that alerts on a `low` counts as a low alert, where it warns that no alert is on for lows and
  where it asks an urgent low for a channel off Nocturne Relay;
- a rule that alerts on a `low` or a `fall` falls back 60 seconds after a send through the relay that
  got no answer;
- after a mute of lows or of highs was used, the rule's page says when that mute does not silence a
  rule with a condition on that side.

**Clear margin.** `threshold`, `rate_of_change`, `predicted`, `iob`, `cob`, `reservoir`,
`pump_battery`, `uploader_battery`, `transmitter_battery`, `temp_basal`, `sensitivity_ratio`,
`eventual_glucose`, `carbs_required`, `glucose_change` and `glucose_extreme` take an optional
`clear_margin`: a decimal in the unit of the leaf's value (mg/dL for glucose,
mg/dL per minute for a rate). It stops an alert chattering at its limit: open below 70, clear only
at 75. The elapsed-time leaves (`staleness`, `site_age`, `sensor_age`, `loop_stale`,
`loop_enaction_stale`, `tracker_age`, `time_since_last_*`, `signal_loss`, any `for_minutes`) take
none: an elapsed time only grows, so a margin there would be a second threshold, not a margin, and
the property is an unknown field on them (§1.4). Absent or `0` is no margin, and the leaf
evaluates exactly as without the member. A margin is read as `value` is: a JSON number in the
decimal range (else `invalid_field`), never negative (`margin_negative`), never above `0` on an
`==` comparison, which has no side to widen (`margin_on_equality`), never above the size of a
`rate_of_change` or `glucose_change` leaf's `value`, whichever way the operator points, since
under a `not` the margin moves the limit the other way (`margin_past_zero`), and never above `0` on a leaf anywhere under a `sustained`
(`margin_under_sustained`, below). `glucose_count` takes none: its tally is a count, not a value
in the unit of a reading.

- **Open.** A rule's excursion is **open** when its tracker state (§6) is `active` or `hysteresis`
  with an excursion: firing, or open and in its wait. Idle, idle awaiting re-arm (§6.3), a rule
  never evaluated (no state), and a state with no excursion are closed. The engine reads it from
  the tracker state the evaluation starts from, before the tree is walked, and it is the same for
  every leaf of the body and the leaf log of that evaluation. It is no new input: a host already
  sends the tracker state. A hold (§6.4) changes nothing about it: held with an open excursion is
  open, held with none is closed. A state is read as it is restored: a hold an older engine wrote
  over (§6.4) is open by its state, and a state string the engine does not know is recovered as
  `active` while it holds an excursion (§6), so it is open. So the evaluation that opens an
  excursion reads closed, the next reads open; the evaluation that closes one reads open, the next
  reads closed.
- **Polarity.** Each leaf occurrence has one path from the root, so it is under an even or an odd
  number of `not`s; no occurrence is under both. `and` and `or` pass their polarity to their
  children unchanged, and `not` turns it. (No margined leaf is under a `sustained`, below.)
- **Widened limit.** While the excursion is open, a leaf with a margin compares against its limit
  moved by the margin toward the side that keeps the **rule** true: the leaf's own true side under
  an even number of `not`s, its false side under an odd number. With the leaf's comparison written
  `reading <op> limit`, the true side of `>`/`>=` is down and of `<`/`<=` is
  up. So `threshold < 70, clear_margin 5` is true below 70 while closed and below 75 while open,
  and `not(threshold < 70, clear_margin 5)` is true at or above 70 while closed and at or above
  65 while open. A rate's limit moves toward zero and at most to it: on `rate_of_change <= -2` a
  margin of `2` makes the open limit `0`, so a "falling" alert holds while glucose is not rising, and
  a larger one is refused (`margin_past_zero`), since it would hold a "falling" alert open while
  glucose rises.
  The comparison keeps its strictness at the moved limit. A move that would leave the
  decimal range keeps the plain limit. While closed, every leaf compares against its plain limit.
  One helper (`CmpOp::widened`) moves every limit.
- **So every margined rule is monotone in the open flag**: a root true while closed is true while
  open, through `and`, `or` and `not` alike, in Kleene's order (false, unknown, true). The evaluation after an opening reads
  the root at least as true, so it does not leave at once, and the evaluation after a close reads
  it at most as true, so it does not open again at once. A margin that narrowed under `not` would
  make `not(threshold below 70, clear_margin 5)` sitting at 72 open, leave and open again on every
  third reading; this rule exists so that it does not.
- **Per leaf.** `predicted` moves the limit for every point. `reservoir` with a lower-bound or
  upper-bound reading (and its floor) decides against the moved limit by the tables above. `temp_basal` moves it for its metric, and
  `transmitter_battery` for its reading.
- **Unknown** is unchanged: a leaf without its fact, or with a stale reading, is unknown open or
  closed, by the same fact and reason (§2.4).
- **No margin under `sustained`.** A leaf with a margin above `0` anywhere under a `sustained`
  node, at any depth, makes the tree unevaluable (`margin_under_sustained`, on the leaf, reported
  once, whatever else is wrong with the tree), in the body, the auto-resolve tree and the snooze alike. A
  `sustained` node keeps one run start (§3 above). A run the margin started or kept alive while the
  excursion was open would carry, after the close, into an evaluation read against the plain limit,
  so the rule would open again before its child had held for `minutes` under the plain limit: one
  start cannot serve two limits, and serving both needs a second stored start this engine does not
  keep. `sustained` is itself the guard against a value that crosses its limit back and forth: use
  it, or a margin on a leaf that is not under one, not both.
- **Auto-resolve** reads every leaf against its plain limit. Its tree is evaluated only while an
  excursion is open (or awaiting re-arm, closed), so a margin there would always apply and be only
  another limit. A margin in it, except one under a `sustained` (above), is read and ignored
  rather than refused, so a stored rule does not
  become unevaluable for a member with no effect. `evaluate_node`, the snooze and the backend's
  separate auto-resolve pass have no tracker and read every leaf closed.
- **`alert_state`** reads another rule's excursion (§3 table) and is unaffected.
- **Leaf log.** Each leaf evaluated alone (§2.4) reads the open flag and its own polarity in the
  tree, so it logs the truth the root read. It reports no limit; `met_by` reports the limit of a
  leaf whose limit names a fact (above).

**Since when a node has held.** Evaluating a node gives its truth and, when it is true,
optionally the instant it has held since. Only a true node reports one. A start ahead of
`now` is clamped to `now` by the rule above, so no elapsed time is negative. An instant
found by searching a comparison ("as the comparison finds it") is rounded up to the 100 ns
tick, so a host that keeps ticks never reads an earlier one. Where a kind could claim an
instant but the claim might not hold for the whole time since, it reports nothing, which
starts the run later, never earlier.

| Node | Reports, when true |
|---|---|
| `pump_suspended`, `override_active`, `do_not_disturb`, `pump_state`, `state_span_active` on the active side, and `sensor_state` | the span's `StartedAt` (for `sensor_state`, its `Since`; nothing without one); with `for_minutes`, the first instant it has held `for_minutes` (`StartedAt + for_minutes`, as the comparison finds it), not `StartedAt`, since the leaf is false until then |
| the same kinds on the inactive side | nothing (no span is the state, and it has no start) |
| `temp_basal` with `metric: rate` | the temp's `StartedAt`: its rate stands for the whole temp |
| `temp_basal` with `metric: percent_of_scheduled` | nothing: the scheduled rate follows the schedule within the temp |
| `staleness`, `signal_loss`, `site_age`, `sensor_age`, `tracker_age`, `loop_stale`, `loop_enaction_stale`, `time_since_last_carb`, `time_since_last_bolus`, `time_since_last_fluid` with `>=` or `>` (`signal_loss` is `>=`) | the first instant the elapsed time since the anchor met the bound, found by the comparison evaluation makes (§1.3, §5.3), on or after the anchor and rounded up to the 100 ns tick; the anchor itself when the comparison already held there |
| the same kinds with `<`, `<=` or `==` | nothing: they hold before a bound, not from one |
| `threshold` against `target_low` or `target_high`, and `predicted` against either | nothing: the target can move at a schedule boundary after the reading |
| `threshold`, `rate_of_change`, `trend`, `glucose_bucket`, `predicted` otherwise, `glucose_change`, `glucose_count`, `glucose_extreme` | `LatestTimestamp`, the newest reading's time, read as the leaf reads its reading (§3 glucose freshness, §4 selection); nothing without one. `predicted` reports it too, although its points are not facts of the reading (§3) |
| `alert_state`, with or without `for_minutes` | nothing: the other alert's trigger, delivery and acknowledgement are its excursion's, not a run of the facts this rule reads |
| `iob`, `cob`, `reservoir`, `pump_battery`, `uploader_battery`, `transmitter_battery`, `sensitivity_ratio`, `eventual_glucose`, `carbs_required`, `time_of_day`, `day_of_week`, `sleep_session_active` | nothing |
| `composite` `and` | the latest of its children's instants when every child reports one, else nothing |
| `composite` `or` | the earliest instant among its true children that report one, else nothing. That child alone has held the `or` true since then, and a child that read false at the node's last evaluation cannot pull a start back past it: the `sustained` bound covers that evaluation |
| `not` | nothing: its child's instant is when the child began to hold, not when it stopped |
| `sustained` | its run's start plus its `minutes`, the first instant it held (as the comparison finds it) |

The lease leaves `next_change_at` (§5.3) a lower bound: a not-true instant changes no root,
leaf or transition, and a run's start only comes into play once the child is true, which is a
change of the child that the child reports itself. A start the lease pushes later only moves
the run's own completion later, and the `sustained` row of §5.3 reads the stored start.

---

## 4. SensorContext

The context is assembled host-side (enricher in the backend; local assembler in
Prelude). For the crate it is pure input data. Fields and their consumers are the table
in §3 plus:

- **The newest reading.** A host builds an alert context from the newest reading dated no more
  than the clock tolerance (§5.4) after `now`, which the crate exports
  (`nocturne_alerts_clock_tolerance_ms`). A reading dated further ahead is skipped until its time
  comes within the tolerance, so the readings that arrive meanwhile keep driving the rules, and
  `LastReadingAt` and `LatestTimestamp` are the selected reading's. Every context a host builds
  for alerts selects so: per reading, the periodic evaluation, the snooze and its trend, and
  replay, whose reading is at or before its tick. Stored readings, and what charts and statistics
  read, are not filtered. A reading within the tolerance is selected, and the engine reads its
  instant as `now`.
- **A newest reading stored after a silence.** A connector marks a reading that it stored from a
  device already silent for a while (`StoredAfterSilence`; CareLink marks one stored more than 20
  minutes after the pump's last upload). It tells what happened, not what the glucose is, so no
  glucose leaf reads it, whatever the rule's bound: `LatestValue`, `TrendRate`, `TrendBucket` and
  `GlucoseBucket` are absent, and `LatestTimestamp` and `LastReadingAt` are its time. Its source still
  gives the sensor state. The mark is set when the row is stored, and neither a later sync nor an edit
  removes it.
- **The primary CGM.** A person can name one CGM the primary (`IPrimaryCgm`). While that CGM has a
  reading with a glucose value dated at most 12 minutes before `now` (`GlucoseConstants.StaleAfterMinutes`)
  and no later than the clock tolerance allows, every context the backend builds reads the newest such
  reading in place of the newest reading, even when another CGM has a newer one, and a copy
  deduplication hides counts. The recent readings, the derived trend and the snooze's trend are then that
  CGM's too, and `LastReadingAt` is its reading's, so a `signal_loss` of under 12 minutes measures the
  primary. A reading of it with no value does not count: the context stays on its last value until
  that is 12 minutes old. After that, or with no primary named and in use, the selection is the one above. The
  selected reading can therefore move back in time, to a reading the primary sent before the other CGM's.
  Nothing is written at the instant the primary falls silent, so the sweep evaluates the reading the
  selection falls back to, as a reading with no recorded evaluation (§5.2).
  The forecast Nocturne computes itself follows the choice of the context: when that is the primary's reading, the
  forecast is made from that CGM's readings alone, of every uploader, so a `predicted` leaf and `latest_glucose` read
  one CGM. When the primary sends again after a gap, there is no forecast until it has a reading at least 2.5 minutes
  older than its newest to give a change. An error code of 1 to 38 counts as a value here but not as a
  measurement, so while the primary sends only those there is no forecast once its last measurement is too old
  (§3). A forecast a loop uploads starts from the glucose the loop used.
- **A newest reading with no glucose value.** It is still the newest reading: `LatestTimestamp`
  and `LatestReceivedAt` are its own, so the context is that reading's. `LatestValue`,
  `TrendRate`, `TrendBucket` and `GlucoseBucket` are absent, and `SensorState` is `no_value`, with
  `Since` the first reading with no value after the last reading that has one, unless a source
  states another state that is not ok (below), which says why. `LastReadingAt` is **the last
  reading with a value**, looked for at most 24 hours back (with none there, the oldest reading
  looked at), because `signal_loss` and `staleness` mean no reading with a value: readings that
  arrive with no value do not hold off a signal-loss alert, as they never have. The engine tells
  this case from no readings arriving by the newest reading's own times, and the judged glucose
  leaves by `SensorState` (§3, sensor state).
- `SensorState` is `{state, since, until, once_lapsed}` or absent: what the sensor's own reports
  say of its readings, `state` one of `warming_up`, `ok`, `calibration_needed`, `error`, `expired`,
  `no_value`, `since` the instant it began where the source says, and `until` the instant the host
  stops counting the report. Absent means nothing is known of the sensor, and every glucose leaf
  reads as it would without the member. **The engine owns the lapse:** a state whose `until` is at
  or before `now` is no state, so a host that evaluates late cannot keep a report its own bound has
  ended, and `until` is a next change of every leaf that reads the fact (§5.3). `no_value` has no
  `until`: it lasts as long as its reading is the newest. `once_lapsed` is `{state, since}` or
  absent: the state that holds from `until`. The host sends it when a reported state replaces the
  `no_value` of a newest reading with no value, with that `no_value`'s own `since`. From `until`
  the engine reads `once_lapsed` as the state, with no `until` of its own, so a `no_value` leaf
  never reads unknown over a reading that still has no value; with `once_lapsed` absent, the lapsed
  state is no state.
- A host fills `SensorState` only from a source that states the state outright, never from elapsed
  time (a warm-up guessed from a sensor start and a device's warm-up length), and only from a
  report of **the newest reading's own source**: the report's device and data source are both
  present, the newest reading's are both present, and each equals the other. A report of another
  device, or one that lacks either member on either side, is no state, so a pump's sensor error
  never holds a low read from a different CGM. A report counts while it arrived at most 12
  minutes (the default glucose freshness bound) before `now`, its arrival being the earlier of its
  timestamp and when the host stored it, so a report dated ahead of the instant it is stored counts
  from that instant, however far ahead it is dated;
  reports are ordered by that arrival, and `until` is that arrival plus 12 minutes. So a report
  dated ahead lasts 12 minutes from when it came, and an old report backfilled now never counts.
  Of reports that arrived at the same instant, a state that is not ok is the newest, then a report
  with no state, then an ok one, then the lower id, so the choice never depends on the order rows
  are read in. Only a state that is not ok holds a glucose leaf, so a report that flagged the sensor
  is not outvoted by one that arrived with it, and no state ranks above ok since it claims nothing
  about the sensor. Only the newest report speaks: when it has no state, the sensor's state is
  absent (a `sensor_state` leaf reads unknown and the glucose leaves are not held), whatever an
  older report said.
- When the backend stores a device status, it reads the status's CareLink `cgm.sensorState`
  (Medtronic Guardian sensors), then its `xdripjs.state` session code (Dexcom G5 and G6 through
  Lookout, Logger and xdrip-js), each through an allowlist, and writes a sensor state report
  (`SensorStateReport`) under the status's device and the data source it was stored under: with the
  first value an allowlist maps, that state; with neither value mapped, a report with no state for
  the first value stated, CareLink's first. A value the allowlists do not map is a state Nocturne
  does not recognise, and it replaces the older state, since the sensor has moved on from what it
  said before: the engine then sees the sensor's state absent (a `sensor_state` leaf reads unknown
  and the glucose leaves are not held), never the older state and never a state name it does not
  know. A status that states neither field (or an empty CareLink value) says nothing new of the
  state: it writes a report only for a transmitter battery or a sensor life left it states, and that
  report names no field, so the reads of the state skip it and the older state stands. The host reads
  the state only from these reports. A newest report
  whose state this build cannot read is no state in the same way. An entry is added only from a real
  upload. CareLink's: `NO_ERROR_MESSAGE` ok, `WARM_UP` warming up, `CALIBRATION_REQUIRED`
  calibration needed, `SENSOR_ERROR` and `CHANGE_SENSOR` error, `SENSOR_END_OF_LIFE` expired.
  xdripjs: `0x02` warming up, `0x06` ok, `0x04`, `0x05`, `0x08` to `0x0a`, `0x0d` calibration
  needed, `0x0b`, `0x0c`, `0x10` to `0x12` error, `0x0f` expired. The routine calibration prompts
  (`0x07`, `0x0e`), a stopped session (`0x01`) and excess noise (`0x03`) are not mapped, so they
  write a report with no state. CareLink
  writes a status and its readings under one device name (`CareLink {family}`) and its connector's
  data source, so they match. An upload through the v1 API names no data source on its readings or
  its statuses, so an xdripjs report has no source to match and is no state. Neither source gives a
  `since`. A reported ok does not replace `no_value`; a reported state that is not ok does.
- `IobUnits` is null, not zero, when nothing stands behind the total: no device reported one, and no
  bolus, temp basal or pump suspension reaches the last 8 hours or still acts. It is the rule of every display
  (`IobCobReading.HasIob`). `CobGrams` is zero with no carbs on record, where a display shows no
  value: most people log no food overnight, and unknown would hold a low rule that carbs on board
  silence. Either is null when a therapy setting its calculation needs is not set.
- `LatestReceivedAt` is when the host received the newest reading, the instant its glucose
  facts' age runs from (§3). The backend sends the instant it stored the reading's row: a
  re-upload under the reading's sync key, or an edit, updates that row and keeps the instant; a
  copy that deduplication links into the reading's group is a duplicate, which canonical reads
  do not return; and an older reading that arrives later is not the newest (the newest is the
  latest by `LatestTimestamp`). A copy that becomes the newest some other way (a new primary after
  the reading is deleted, a reading deduplication does not match) carries its own instant.
  Absent, the age runs from `LatestTimestamp`.
- `TrendRate` is the reading's stored (vendor) rate, used unchanged. Without one, it is
  derived as `(mgdl - previous.mgdl) / minutes between them` from the nearest earlier
  reading of the same stream and the same uploader with a glucose value. A stream is the
  registered device the reading is attributed to, else its `(data_source, device)` pair. The
  uploader is the reading's `data_source`; a null and an empty one are the same uploader and
  match nothing else. So when two apps upload one registered CGM, another app's copy of a
  reading is never the earlier reading, linked by deduplication or not. That earlier reading
  may be a copy deduplication hides or a reading of a bucket its stream lost to another
  stream, but never a copy in the reading's own duplicate group (one uploader can send a
  reading twice under two ids at one timestamp). A pair under **30 seconds** apart
  (a duplicate timestamp included) or over **15 minutes** apart gives null; exactly 30
  seconds and exactly 15 minutes derive. A reading without a glucose value derives nothing.
  Replay derives by the same rule from the readings it loads.
- `TrendBucket` is the bucket of `TrendRate` (`> 3` rising_fast, `> 1` rising, `>= -1`
  flat, `>= -3` falling, else falling_fast, mg/dL/min). With `TrendRate` null it is the
  bucket of the reading's stored arrow (`TripleUp`/`DoubleUp` rising_fast,
  `SingleUp`/`FortyFiveUp` rising, `Flat` flat, `FortyFiveDown`/`SingleDown` falling,
  `DoubleDown`/`TripleDown` falling_fast; any other arrow, or none, gives null). The arrow never becomes a `TrendRate`.
- **Forecast series.** `Predictions[]` (wire `predictions`, an array of `{offset_minutes,
  mgdl}`) is the `default` series, in the shape it has always had. `PredictionCurves` (wire
  `prediction_curves`, an object from curve name to such an array) holds the named curves. A
  `default` key there is not read: `default` is `predictions`, so a context can never carry two
  defaults. A host that sends only `predictions`, and every stored replay input, reads as before.
  The backend sends every curve its prediction source returns, each under its name, with the
  offsets it gives `default` (the `i`-th value at `i * interval` minutes after the forecast's start,
  counted from the minute of `now`: a point in the current minute is at `0` and counts, and an earlier
  one is left out, so `within_minutes` looks ahead from now however old the forecast is; a forecast
  that has ended, or that starts more than 5 minutes ahead of `now`, is absent, and so is one named
  curve that has ended, which `min_of` and `max_of` then leave out), and
  `default` unchanged to the byte. Its device-status source, for an OpenAPS, AAPS or Trio upload,
  stores oref's `predBGs` `IOB`, `COB`, `UAM` and `ZT` curves, and its `default` is the `IOB` curve
  (or, without one, the first of `COB`, `ZT`, `UAM` uploaded), so a rule that selects `iob` there
  reads what an unnamed one reads. A Loop upload has one forecast, `default`, and no named curve.
  Its server-side oref source sends oref's main forecast as `default` and the four curves by name.
- **Undoing oref's trim.** oref shortens its curves (`OrefCurveTails`): it pops trailing equal
  values from `IOB`, `COB` and `UAM` while more than 13 remain, and cuts `ZT` where it turns up
  above target. So curves of unequal length are the normal case, and read as sent, `min_of`/`max_of`
  would stop at the shortest. For a source whose algorithm is oref (the prediction response names it:
  the snapshot's for the device-status source, oref for the server-side run), the backend carries
  each named curve that ends before the longest named curve out to that length by holding its last
  value. `IOB`, `COB` and `UAM` are extended only when at least 13 values long, the shortest a
  trimmed curve can be; a shorter one simply ends, and is read as sent. `ZT` is extended at any
  length. For `IOB`, `COB` and `UAM` the held value is exact. For `ZT` it is a lower bound of a
  rising tail, so what it keeps exact depends on the comparison, not on the selector. It is exact
  for `min_of` with `<` or `<=`: a held point equals ZT's last kept value, which the minimum was
  already at or below there, so it cannot make the leaf true, and a lower point of another curve
  past ZT's end is a real low. For any other comparison over a list that holds ZT it can read too
  low: `max_of` and `min_of` with `>` or `>=` can miss a value above the limit that only the
  zero-temp tail would give, and `max_of` with `<` or `<=` can be true where the real zero-temp tail
  is higher. `curve: zt` reads ZT's own values and is the same with or without the extension (below).
  `default` is never extended, so it stays as it has always been sent. A single `curve`
  gives the same truth and the same met point either way: every held point equals the last kept
  one, which comes first.
- **Recent readings.** `GlucoseSeries` (wire `glucose_series`, an array of `{at, mgdl}`) is what the
  windowed leaves read (§3, windows). The backend fills it only for a rule that reads it: every
  reading with a glucose value of the newest reading's stream and uploader, chosen as `TrendRate`
  chooses its earlier reading (above): a copy deduplication hides and a reading of a bucket its
  stream lost to another stream are in it, since with two apps uploading one CGM the uploader's own
  copy is often the hidden one, and a copy in the newest reading's own duplicate group is not. It
  runs from 180 minutes before the newest reading (the longest window) up to and including the
  newest reading itself. A reading the
  selection tolerance leaves out of the context (above) is not in the series. Replay fills it per
  tick from the readings it loads, by the same rule. The engine reads the points in any order and
  ignores one outside a window; two at one instant are one point, the last listed.
- **`TargetLow` and `TargetHigh`** (wire `target_low`, `target_high`, mg/dL decimals) are the ends of
  the profile's target range in effect at `now`, which a limit can name (§3, a limit from a fact). The
  backend fills them only for a rule that names one, from the same lookup that places
  `GlucoseBucket`: the target range the profile gives at `now`, which is the same entry the
  backend's target-range resolver returns for any other reader. That is the schedule the
  activation resolver gives: the active activation's snapshot when the resolver reads it, else the
  active profile's stored version at `now` (its newest before its first). A snapshot that is read and
  carries no targets gives no entry, whatever the store holds. The entry in force is read at the local
  time of day shifted by the activation's timeshift, in the patient's timezone, else the snapshot's,
  else the profile settings', else UTC. With no entry the bucket falls back to its clinical defaults
  and the targets stay absent, so a bucket rule still reads while a target rule waits. An entry whose
  low and high are equal is a single target and gives no range: `TargetLow` and `TargetHigh` are both
  that value, and the bucket takes 70 and 180 in its place, with the entry's other bounds. When the read
  fails, both are absent and both rules wait. Replay fills them per tick, from the profile and
  schedule in effect at the tick.
- **`TargetRangeHoldsUntil`** (wire `target_range_holds_until`) is the first instant after `now` at
  which that range, and with it `GlucoseBucket`, can be another with no write. The backend sends it
  with either: the next instant the schedule changes entry by the local clock it is read in, or
  earlier where the activation in force, the stored version or the timezone it is read with changes
  (a temporary profile switch ends), and at most a day after `now`, which it sends when nothing
  changes before. A boundary inside a DST gap is the instant the gap ends; one inside a fold is both
  instants it is read and the fold itself, where the clock steps back over it. Absent when the range
  was not read, or the read failed.
- **`ApsDetermination`** (wire `aps_determination`: `{at, eventual_mgdl?, carbs_required_grams?}`)
  is the newest determination of the loop at or before `now`, or absent with none. The backend
  reads the newest APS snapshot at or before `now`, at any age (the engine judges the age, §3):
  `at` is its timestamp, `eventual_mgdl` its eventual glucose, and `carbs_required_grams` the
  `carbsReq` of the same command its eventual glucose came from. An OpenAPS, AAPS or Trio command
  that carries no `carbsReq` sends `0`: oref leaves the key out when the carbohydrate it needs is
  under its own threshold or the low it foresees is too far ahead to act on, which is the loop
  saying it needs none. A Loop determination, which reports no such value, and a command the host
  cannot read send no `carbs_required_grams`, which the leaf reads as absent. The engine receives a
  number or nothing; this rule is the host's.
- **An enum name the engine has no member for.** A host newer than the engine can send one in
  the context (a bucket, a pump mode, a state-span category, a forecast curve). The context still
  reads, and the name degrades only the fact that carries it, by what each leaf can honestly say:
  - `trend_bucket` and `glucose_bucket`: read as an absent bucket, so `trend` and
    `glucose_bucket` are **unknown**, whatever bucket the leaf names.
  - `active_pump_modes[].mode`: the entry is kept with no mode, so the pump is in some mode the
    engine cannot name, which may or may not be the mode a `pump_state` leaf names. With no
    entry for that mode the leaf is **unknown** wherever the answer depends on it, and
    **false** where every mode gives false (the table in §3); an entry for the mode it names
    decides it whatever else is active. The one change over time, false to unknown when
    `for_minutes` has passed, is a next change (§5.3). Several entries are each kept: the
    context lists one entry per active span, in any order, and a repeated mode is not an
    error.
  - `sensor_state.state`: read as a state that is **not ok, state unknown**. The judged glucose
    leaves are unknown by `sensor_state` with reason `unrecognised`, and a `sensor_state` leaf is
    unknown, whatever states it lists. A name the engine cannot place may be a state that makes a
    glucose value unreliable, and treating it as ok would let a warm-up value fire a low; treating
    it as absent would read that value as good. Unknown holds the rule (§6.4) and the 24-hour bound
    tells the person.
  - `active_state_spans[].category`: the span is ignored. A `state_span_active` leaf names a
    category the engine knows, and a span of a name the engine does not know is a different
    category, so it can neither be the leaf's span nor stand for its absence. The leaf reads
    the known spans alone. A key of `overrun_state_spans` with such a category is ignored in the same
    way. This assumes a category keeps its name: a host that renames one the
    engine knows must send the new name only once the engine knows it.
  - `prediction_curves` keys: the curve is dropped. A `predicted` leaf selects only names the
    engine knows (an unknown one is `unknown_value`, §1.4), so a curve of another name is never a
    series it lists, and it cannot reach an unnamed `predicted`, which reads `default` alone.
  - A state span's `state` is free text matched exactly, not an enum.

  A condition operand naming an unknown member is a different case: the tree cannot be
  evaluated (§1.4).
- **One entry per key.** A host sends one `active_state_spans` entry per `(category, state)`, one
  `active_trackers` entry per `tracker_definition_id` and one `active_alerts` entry per `alert_id`.
  If two entries share a key anyway, the last one in the list wins, as a tolerance, and the earlier
  ones are not read. A span the engine ignores (an unknown category, above) takes no part. The
  backend holds all three facts keyed, so it cannot send a duplicate.
- `CurrentRuleId` / `CurrentPath`: threading state for sustained timers; provided by the
  driver (orchestrator/sweep/replay), maintained by the container evaluators as they
  descend.
- Cold-start flags `HasEverApsCycled`, `HasEverPumpSnapshot`, `HasEverUploaderSnapshot`,
  `HasEverApsSensitivity`: distinguish "never had this data" from "data is old/absent".
  Guarded leaves are listed in §3; a guard that is false makes its leaf unknown.
  `UploaderBatteryPercent` is the newest level each device reported in the last 30 minutes, and the
  lowest of those; with none that recent the backend sends no level and a false guard, so the leaf
  is unknown and never reads an old level. `PumpBatteryPercent` is the level of the newest pump
  status. A CareLink status can leave its level out between two that have one; the backend then sends
  the last level of that pump from the 14 days before (`CareLinkLevels`). Facts whose
  absence is naturally meaningful
  (`ActiveTempBasal`, `ActiveOverride`, `ActiveDoNotDisturb`, `ActivePumpModes`,
  state spans) have **no** flag.
- **Unread facts.** For a fact whose absence is an answer, a host that could not read it, because the
  read failed or because it may not, says so: `ActiveOverrideUnknown`, `ActivePumpSuspensionUnknown`,
  `ActiveDoNotDisturbUnknown`, `ActivePumpModesUnknown`, `SleepSessionUnknown`, `ActiveAlertsUnknown`,
  `ActiveTrackersUnknown`, `LastCarbUnknown` and `LastBolusUnknown` (wire
  `active_override_unknown` and so on, booleans, absent is false), and `ActiveStateSpansUnknown` (wire
  `active_state_spans_unknown`, an array of `{category, state}`), which lists the keys of
  `ActiveStateSpans` it could not read. An entry there with no state covers its whole category; one with
  a state covers that state only, so a host that could not answer the "any of category" key sends the
  entry with no state. A category the engine has no member for is dropped. `ActiveTrackersUnknown` and
  `ActiveAlertsUnknown` (wire `active_trackers_unknown` and `active_alerts_unknown`) say the same of
  every entry `ActiveTrackers` and `ActiveAlerts` lack, so a `tracker_age` or `alert_state` over a
  missing one is unknown whatever it asks. The leaf is then
  unknown for `is_active` true and false alike, with `for_minutes` or without. A span or an entry that is present is
  read whatever its mark says, and a host that sends no mark gets the results it always got. The mark is
  read by the condition leaf only: Do Not Disturb as a gate on delivery (§7) is the host's.
  **Host.** The backend reads each fact on its own, so a read that fails leaves its own fact unread and
  every other rule decided. It marks what its read of the store failed on; a fact whose absence is
  already unknown needs no mark on the wire and is sent absent. A failed read of the target range, of IOB,
  of COB, of the forecast or of the running temp basal is unknown for that pass and does not count as an
  unread fact below. A stored number no body or pump can
  have (`ValueLimits`) is absent, and a live read of a device record passes over one dated more than 24
  hours ahead (`FutureDatedReadings`). A pass that failed to read a fact
  decides its rules and is not recorded as complete, so when it claimed a reading the sweep evaluates that
  reading again (§5.2). A pass another write started leaves the rule to the sweep when it is wall-clock
  (§5.1), and otherwise, as `sleep_session_active` is, to the next reading or write it reads. A replay (§8)
  reads a failed read as unknown at that tick. Do Not Disturb also gates every
  delivery, so a failed read of its settings or windows fails the pass, as it always did, and nothing is
  decided as "off"; when only the tenant's time zone could not be read, the schedule is a guess in UTC,
  which the gate goes on to use, and the leaf is marked unless a manual window answers it.
- `OverrunStateSpans` (wire `overrun_state_spans`, a list of `{category, state?}`) lists the keys whose
  newest span has no end and is past its longest run (§3), so nobody knows whether it still runs. The
  leaf is then unknown, as for an unread key, with two differences: an entry covers its own key only,
  so one with no state says nothing about a leaf that names a state, and it is what the store answers,
  so the pass is recorded as complete. It is read only for a key with no span in `ActiveStateSpans`;
  absent is empty, and an engine older than the member reads the key as not active.
- `ActiveTempBasal` is what the pump runs at `now`, and `ActiveTempBasalUnknown` says that its
  absence is not an answer. With a temp present the flag is not read, and absent it is false.
  **Host.** The backend reads both from the delivered basal the dashboard shows
  (`CurrentBasalReader`), so a temp with no end stops at the next record and after 24 hours at the
  latest. A suspension the pump reports only as its mode is a temp of 0 U/h from its start, where no
  temp basal record covers it: a temp with a known rate that is still on record then keeps its rate,
  so `pump_suspended` is the condition for a suspension. The backend sends the flag in three cases:
  what runs has no known rate, nothing runs and the last temp or suspension ended only because the
  24 hours passed, with no record of its end, or the read failed. A temp that ended
  at its own end, at a cancel or at a later record leaves no temp and no flag, so its rules read
  false. An unknown temp follows the rule's `on_unknown`: under `hold` it opens nothing, and an open
  excursion is held up to the hold bound (§6.4).
- `ActiveAlerts`: `Dictionary<Guid, {State, TriggeredAt, AcknowledgedAt, UnacknowledgedSince, DeliveredAt}>` — live state
  of *other* rules, for `alert_state`. State strings observed: `"firing"` (open
  excursion); `AcknowledgedAt` non-null marks acknowledged. `UnacknowledgedSince` is when a long
  gap ended the excursion's last acknowledgement (§6.5.8), absent when none did.
  `DeliveredAt` is since when somebody knows of the alert: it reached somebody outside the app, or a
  person acknowledged it. It is absent while neither happened.
  An alert that Do Not Disturb muted is `firing` and not delivered, so a rule that must sound when
  nobody heard the other alert asks for `delivered`, not `firing`. It stays delivered when it is
  acknowledged or snoozed, or when Do Not Disturb begins, since somebody was told.
  **Host.** The engine knows no channels. The backend sends the earlier of the acknowledgement in
  force, unless it is the automatic one of an info rule, and the first `delivered` delivery of the
  open excursion, through a channel that reaches somebody
  outside the app (`ChannelDestinations.ReachesOutsideApp`): a chat platform, an email, a webhook or
  Home Assistant. An `in_app` notice alone does not count, nor does a `device_action`, which
  can show on a connected computer that nobody sits at, or be left to an app that alerts by itself and
  does not report back. A delivery still pending, or one the platform
  later reports as failed, does not count, so a rule may open in the seconds before the platform
  answers. An acknowledgement that a long gap ended (§6.5.8) no longer counts, so a
  rule that waited on it alone can open. A host that sends no `DeliveredAt` reads `delivered` as
  false, which holds nothing back.
  An engine from before `delivered` existed cannot evaluate a rule that names it, so the backend
  gives Prelude `firing` in its place until the app says that it knows the state (`AlertStateWords`).
- Timezone resolution order (where applicable): per-rule condition timezone → tenant
  timezone (`TenantTimeZoneId`, IANA id) → UTC.
- **Which ids resolve** is itself normative, because it decides whether a rule fires at
  all. A per-rule `time_of_day.timezone` is condition JSON (§1.1): it is exactly an IANA
  tzdb name, including tzdb *backward links* (`Etc/Greenwich`, `US/Pacific`,
  `Asia/Calcutta`). Anything else, a Windows id (`AUS Eastern Standard Time`), another
  case (`ETC/GMT-2`) or `""`, is `invalid_field` on `timezone`, so the tree cannot be
  evaluated (§1.4).
- The tenant zone is tenant data, not condition JSON. The crate resolves an exact IANA id,
  then retries case-insensitively over `chrono_tz::TZ_VARIANTS`, since connector data
  carries mis-cased ids in bulk (production has ~240 rows spelling `Etc/GMT-2` as
  `ETC/GMT-2`). A Windows id does not resolve (`chrono_tz` has no CLDR mapping), so the
  .NET host rewrites one to IANA before it sends the tenant zone; another host must do the
  same. An unresolved tenant zone falls back to UTC.

---

## 5. `signal_loss` and wall-clock evaluation

`signal_loss` is an ordinary leaf, at the root or inside a tree:

| Payload | Inputs | Semantics | Null / guard behaviour |
|---|---|---|---|
| `timeout_minutes` (int) | `LastReadingAt`, `LatestTimestamp`, the rule's `enabled_at`, now | `now - LastReadingAt >= timeout_minutes`, compared as exact durations (no minute rounding) | no reading history ⇒ `now - enabled_at >= timeout_minutes`, and **unknown** without `enabled_at` (§3, "No reading ever"); only `LastReadingAt` null ⇒ infinitely stale ⇒ true |

It is `staleness{operator: ">=", value: timeout_minutes}` with an exact-duration compare.

The leaf can only turn true *between* readings — a reading arriving sets `LastReadingAt`
to the reading's time — so per-reading evaluation alone never fires it. It is one of the
wall-clock kinds below.

### 5.1 Wall-clock evaluation

A **wall-clock kind** is one whose truth can change while every fact except `now` stands
still: it measures elapsed time against an anchor that a reading does not move.

| Wall-clock | Anchor |
|---|---|
| `signal_loss`, `staleness` | newest reading; with no reading history, the rule's `enabled_at` (§3) |
| `loop_stale`, `loop_enaction_stale` | last loop cycle / enactment |
| `site_age`, `sensor_age`, `tracker_age` | site change, sensor start, tracker start or schedule |
| `time_since_last_carb`, `time_since_last_bolus` | last treatment |
| `time_since_last_fluid` | last fluid intake |
| `alert_state` | the other alert's trigger, delivery or acknowledgement (`for_minutes`) |
| `pump_suspended`, `override_active`, `do_not_disturb`, `pump_state`, `state_span_active` | start of the span (`for_minutes`) |
| `sensor_state` | the state's `since` (`for_minutes`) |

Every other kind is not wall-clock. Two cases are deliberate:

- **`sustained`** is a container. Over a reading-driven child its timer only extrapolates
  the last reading, so it does not by itself make a rule wall-clock.
- **`time_of_day`, `day_of_week`** are calendar gates over reading-driven leaves; the next
  reading bounds how late a gate opening is noticed.

A rule is wall-clock when its root kind, any node of its condition tree, or, while
auto-resolve is enabled, any node of its auto-resolve tree is a wall-clock kind. Every
host must evaluate enabled wall-clock rules periodically as well as per reading, through
the normal driver sequence (§7). Otherwise such a rule stays unfired for as long as no
reading arrives. A host may instead evaluate such a rule at its last evaluation's
`next_change_at` (§5.3), but only while every fact the rule reads (§5.2) is one that
moves only through writes that evaluate the rule. The backend does this from
`AlertSweepJob` every 30 s per tenant; Prelude needs an equivalent evaluation. The
crate's `wall_clock::references_wall_clock` reads a rule's kinds as §5.2 does, and the
backend's sweep asks it which rules to evaluate.

A rule that reads `target_range` (§5.2) and is not wall-clock is evaluated once more, where the
range can move with no write (`TargetRangeHoldsUntil`, §4), so a rule below a target of 70 that
rises to 80 at 07:00 opens there with glucose at 78 and not at the next reading. It is not evaluated
there when the newest reading has no value or is stale by the rule's bound (§3). For a leaf that
judges the reading the evaluation could only start a hold (§6.4), which an outage starts for no other
rule over readings alone. A `predicted` or `eventual_glucose` leaf could still be known then, and by
choice waits as well, for the next reading or the next write of its forecast or determination. The backend's sweep
does it at its first run at or after that instant: it reads the rule's recorded `next_change_at`
(§5.3), which is no later than the instant until an evaluation past it records a later one. The
rule's other changes (its reading going stale, a `sustained` run, a calendar edge) stay with the next
reading, as for any rule that is not wall-clock.

The backend also evaluates a rule that reads `uploader` and is not wall-clock once when the last
recent level of an uploader lapses (§4). A phone that goes silent often takes the readings with
it, so nothing else would start the hold that keeps an open alert open and ends it at 24 hours (§6.4).

A periodic evaluation uses the context the per-reading path builds for the newest
reading, with only `now` advanced. Its `LastReadingAt` / `LatestTimestamp` /
`LatestReceivedAt` are that reading's (null when there has never been one), and its glucose
facts are that reading's however old. Up to the rule's freshness bound after the reading's
arrival (§3) the reading-driven leaves repeat the verdict of the last per-reading evaluation;
past it they read unknown, as they would on any evaluation then.

A rule whose `on_unknown` is `met` or `not_met` (§6.4) is wall-clock as well when its root kind,
a node of its condition tree or, while auto-resolve is enabled, a node of its auto-resolve tree
is `threshold`, `rate_of_change`, `trend`, `glucose_bucket`, `eventual_glucose`,
`carbs_required`, `glucose_change`, `glucose_count` or `glucose_extreme`: such a leaf turns unknown when its reading or determination goes stale, with only `now` advancing, and the rule reads that as a known value that
moves the tracker. `references_wall_clock` reads the rule's `on_unknown` for this.

Under `hold` a rule needs no evaluation at that instant, unless another of its nodes changes
there (§5.3). Going from known to unknown, a leaf
cannot turn a known root into the other known value (Kleene's connectives are monotone in what
is known, and `sustained` returns unknown on an unknown child), so an evaluation there either
reads the root an evaluation a tick earlier reads, or holds. A held evaluation sets and clears no
timer over the stale leaf, makes no tracker call before its hold's bound (§6.4), resolves nothing
and keeps a re-arm hold (§6.3); the one thing it does, closing an elapsed hysteresis window, the
sweep does for every rule whatever it evaluates (§6.1). So the evaluation is the same as no
evaluation, and the next one, per reading or periodic, decides, but for two records. A
`sustained` node whose child it finds false may take that evaluation as its not-true instant,
when the node's lease has run out (§3). The child was false there whatever the stale leaf reads,
so it was false on the evaluation before too, with only `now` advancing, and that evaluation or
its lease covers it. Missing the evaluation at the staleness instant leaves the earlier record,
so a later run may start up to the lease earlier, but never before an evaluation that found its
child false. And the first held evaluation records the hold's start (§6.4): missing it starts the
hold at the next held evaluation, so its bound comes later, never earlier.

The excursion tracker dedupes: a continuing outage is `continues`, and the first evaluation
after readings resume feeds false, so the excursion goes through hysteresis and closes like
any other.

A periodic evaluation is an evaluation to the tracker (§6): an excursion in hysteresis closes
on the next false one, or at the sweep's close (§6.1). A rule that waits before it clears says
so with a `sustained` wrapper, which does not depend on the cadence.

### 5.2 Context facts

A **context fact** is a group of `SensorContext` fields (§4) that a host fills from one
source. The crate's `facts::reads(kind)` gives the facts a kind's own evaluator reads, and
`facts::rule_reads(rule)` the facts of every kind of a stored rule; `references_any(rule,
facts)` is whether that set meets `facts`.

A rule's kinds are its root kind, the kinds of its body and, while auto-resolve is enabled,
the kinds of its auto-resolve tree. The root `condition_type` is exactly a kind's wire
name, and anything else gives the rule no kinds. The root kind counts
whatever its body. The body's kinds count only when it can be evaluated (§1.4), nested
kinds resolving as node dispatch resolves them (§1.2). The auto-resolve tree's kinds count
whenever auto-resolve is enabled and the tree is present, not `null` and evaluable, even
when the body is not and evaluation would skip the rule. `references_wall_clock` (§5.1)
reads a rule's kinds the same way.

| Fact | `SensorContext` fields | Kinds that read it |
|---|---|---|
| `glucose` | `LatestValue`, `LatestTimestamp`, `LatestReceivedAt`, `LastReadingAt`, `TrendRate`, `TrendBucket`, `GlucoseBucket` | `threshold`, `rate_of_change`, `signal_loss`, `staleness`, `trend`, `glucose_bucket`, `glucose_change`, `glucose_count`, `glucose_extreme` |
| `sensor_state` | `SensorState` | `threshold`, `rate_of_change`, `trend`, `glucose_bucket`, `sensor_state`, `glucose_change`, `glucose_count`, `glucose_extreme` |
| `predictions` | `Predictions`, `PredictionCurves` | `predicted` |
| `insulin` | `IobUnits`, `LastBolusAt`, `LastBolusUnknown`, `ActiveTempBasal`, `ActiveTempBasalUnknown` | `iob`, `temp_basal`, `time_since_last_bolus` |
| `carbs` | `CobGrams`, `LastCarbAt`, `LastCarbUnknown` | `cob`, `time_since_last_carb` |
| `pump` | `ReservoirUnits`, `ReservoirIsLowerBound`, `ReservoirIsUpperBound`, `ReservoirFloor`, `PumpBatteryPercent`, `HasEverPumpSnapshot` | `reservoir`, `pump_battery`, `pump_suspended` |
| `aps` | `LastApsCycleAt`, `LastApsEnactedAt`, `HasEverApsCycled`, `SensitivityRatio`, `HasEverApsSensitivity` | `loop_stale`, `loop_enaction_stale`, `sensitivity_ratio` |
| `uploader` | `UploaderBatteryPercent`, `HasEverUploaderSnapshot` | `uploader_battery` |
| `transmitter` | `TransmitterVoltageA`, `TransmitterVoltageB`, `TransmitterResistance`, `TransmitterDays` | `transmitter_battery` |
| `state_spans` | `ActiveOverride`, `ActivePumpSuspension`, `ActivePumpModes`, `ActiveStateSpans`, the `Unknown` mark of each, and `OverrunStateSpans` | `override_active`, `pump_suspended`, `pump_state`, `state_span_active` |
| `device_ages` | `LastSiteChangeAt`, `LastSensorStartAt` | `site_age`, `sensor_age` |
| `trackers` | `ActiveTrackers`, `ActiveTrackersUnknown` | `tracker_age` |
| `sleep` | `SleepSessionActive`, `SleepSessionUnknown` | `sleep_session_active` |
| `active_alerts` | `ActiveAlerts`, `ActiveAlertsUnknown` | `alert_state` |
| `do_not_disturb` | `ActiveDoNotDisturb`, `ActiveDoNotDisturbUnknown` | `do_not_disturb` |
| `time_zone` | `TenantTimeZoneId` | `time_of_day`, `day_of_week` |
| `aps_determination` | `ApsDetermination` | `eventual_glucose`, `carbs_required` |
| `glucose_series` | `GlucoseSeries` | `glucose_change`, `glucose_count`, `glucose_extreme` |
| `fluid` | `LastFluidAt` | `time_since_last_fluid` |
| `target_range` | `TargetLow`, `TargetHigh`, `TargetRangeHoldsUntil`, and the range `GlucoseBucket` is placed in | `glucose_bucket`, and a `threshold`, `predicted` or `eventual_glucose` whose `value_from` names `target_low` or `target_high` |

The containers `composite`, `not` and `sustained` read no fact; a `sustained` timer is
evaluation state, not context. `pump_suspended` reads two facts: its guard is the pump
snapshot and its anchor the suspension span. No field carries a therapy profile or
schedule as such; the target range reaches the context through `GlucoseBucket`, which a
host derives from the reading and the entry the target range resolver gives (§4, `TargetLow`
and `TargetHigh`), so `glucose_bucket` reads `target_range` as well as `glucose`, and through
`TargetLow` and `TargetHigh`.
A leaf reads the facts of its kind and of the fact its limit names (`facts::leaf_reads`):
`target_range` for a target, `glucose` and `sensor_state` for `latest_glucose`. So
`facts::rule_reads` counts the limits of a rule's leaves as well as its kinds. The judged glucose leaves read
`sensor_state` too: a state that is not ok makes them unknown (§3). A `sensor_state` leaf reads
`glucose` as well: with no state, a reading with a value says the sensor is not `no_value`.
`now` is not a fact: it is an argument to evaluation.

A host uses facts to evaluate rules on writes other than glucose: a write evaluates the
enabled rules that read a fact it moved. This only adds evaluations. A glucose reading
still evaluates every enabled rule, and the periodic evaluation of §5.1 every wall-clock
rule, because some facts move with time and no write (insulin and carbs on board decay,
spans and windows end, the target range and calendar gates follow the clock), and §5.1's
bound on a calendar gate holds only if every reading evaluates such a rule. Which writes
move which facts, derived ones included, is the host's record-to-fact map, not the
crate's.

The backend's map is `ContextFactWrites`: the facts a committed write of each V4 record type
moves, and for each fact whether every write that moves it announces itself and whether it
also moves with the clock. Every V4 repository announces each committed write, a restore as a
creation, through the record-changed event, and so does a data source purge. The legacy treatment
writes that go around the repositories announce too: a V1 or V3 delete, a source's delete and a
find-query delete name the record types that lost rows, a reclassified treatment the types of the
records it dropped, and a client id rekey every type it can move. Deduplication announces the record
types whose shown copy it changed: a reconcile batch, the flag audit and each slice of a full run,
once their changes have committed, naming no record. After the commit, outside the write's request,
the backend adds the facts the write moved to its tenant's pending set
(`AlertFactEvaluationScheduler`):

- A moved `glucose` fact starts an evaluation at once, with every fact pending for the tenant. It
  joins only an evaluation that has not yet begun; once one has begun, a new glucose change starts
  its own, overlapping it. So a glucose change never waits on another evaluation's delivery. The
  reading is claimed before the evaluation dispatches, so an overlapping pass on the same reading
  stops after its canonical read, and the rule lock and the evaluation gate serialise what
  overlapping passes decide.
- Per rule, the backend remembers the reading the engine last evaluated the rule with and when the
  pass that read it began reading. Every pass, a write's and the sweep's, takes its place in one read
  order before it reads anything. Before evaluating a rule, under the rule's evaluation lock, a pass
  skips that rule alone when a pass that began reading after it has already decided the rule on a
  different reading (a later read that found an older reading saw the newer one deleted; a correction
  at the same timestamp is ordered by its read). It then goes on to the next rule. A rule a later pass
  never reached, never selected or failed on is still evaluated. So a delivery that holds an older pass
  cannot let it drive a rule after a newer reading decided it. A write's pass is not skipped for a later
  pass on the same reading, which may have failed to read a fact this one read: it can decide the rule
  from a fact changed since, which the next pass or sweep corrects. The sweep, whose next run evaluates
  the rule again or waits for the next change the later pass recorded, is: a sweep that read a fact before a write changed it cannot record its next change
  (§5.3) over the write's, close what the write opened, or auto-resolve the rule. The
  sweep's own decisions stop no pass: a write's pass that took its place first and read last can have the
  newer reading. That pass can then re-decide a rule the sweep just decided with a newer reading, which
  the next pass or sweep corrects.
- Any other fact starts one evaluation 1 s after the tenant's last unhandled change, and no
  later than 5 s after its first, once the tenant's previous such evaluation has ended. A write of
  200 treatments is one evaluation. A change during an evaluation is taken by the next.
- A `glucose` move that is not a reading (a target-range schedule moves the bucket) evaluates the
  rules that read `glucose` even when the reading was just evaluated.
- A rule is first evaluated when it is saved, not at the next reading. A save that creates a rule,
  enables one, or changes its condition, auto-resolve, glucose freshness bound or `on_unknown`, and
  leaves it enabled, names the rule to its tenant's pending set once the save has committed
  (`AlertRuleRearm`, which every such writer but the dev-only sample data seeder saves through). The named rules are evaluated as a
  non-glucose fact is, after the same debounce, or with a glucose evaluation that has not yet begun,
  against the reading already evaluated and past its claim. A disabled rule, and a save that changes
  only what the evaluation does not read (the name, the channels, the smart snooze), names nothing.
  A save inside a transaction its caller opened (a tracker's managed rules created with the
  tracker) names its rules once the caller has committed.
- The evaluation selects the tenant's newest usable canonical reading, as a reading's does, and
  evaluates the enabled rules that read a moved fact and the enabled rules a save named, or every
  enabled rule when a reading not yet evaluated moved `glucose`, in a scope of its own pinned to the
  tenant, with none of the writing request's execution context. With no usable reading it evaluates
  nothing.

Pending work lives in one process. On shutdown, after the server has drained its requests, every
pending evaluation starts at once and the host waits for them, until its shutdown timeout. Work the
timeout cuts off, and an evaluation that fails, records nothing. A write lands in the process that
took it: two processes each evaluate their own writes, and the rule lock and the evaluation gate
serialise what they decide.

The sweep makes good a reading whose evaluation never completed:

- A pass on a reading it claimed records, per tenant and in one statement of its own, that reading
  (its timestamp, value and trend rate, the claim's key) once it has decided every enabled rule
  (`alert_evaluated_readings`). A pass in which a rule threw, or that could not read a fact
  (§4, unread facts), records nothing and releases its claim;
  a pass that skipped a rule a later pass decided records nothing and keeps its claim; a pass
  that did not claim the reading records nothing. A record that fails to write is logged and the
  evaluation stands.
- Each run, the sweep compares the newest reading the alert contexts select (a reading with no value
  included, §4) with the tenant's record. A tenant with no enabled rule reads neither; one with no
  reading reads only its newest. When they differ and the reading was stored at least 10 s before
  the run (`AlertSweepJob.LostEvaluationGrace`), the sweep evaluates every enabled rule against it
  through the write's own evaluation (`CanonicalAlertEvaluator`, the same claim, enrichment,
  orchestrator and rule gate). The grace measures the reading's stored time against the API's clock;
  a stored time ahead of the sweep's clock, which another process's clock running ahead gives, is
  evaluated at once. A glucose write's evaluation starts with no debounce and normally completes in
  well under a second, so the grace passes it only when it was lost.
- A reading that arrived more than 1440 minutes before the run (`AlertSweepJob.LostEvaluationReach`,
  the largest `glucose_freshness_minutes`, §3) is not evaluated, recorded or logged, and its record
  is not read. Every glucose leaf ages a reading from its arrival and reads such a reading as stale,
  so its evaluation can open nothing through glucose; it would only start holds (§6.4) that no
  evaluation started before. (A rule whose `on_unknown` is `met` or `not_met` is wall-clock and is
  evaluated as §5.1 says.) A reading stored less than 1440 minutes ago is evaluated however old
  its timestamp is.
- The sweep runs a tenant once a process takes its run: on a single process whose shutdown cut an
  evaluation off, that is the restart. From then, an evaluation that died with its process, that
  the shutdown timeout cut off, or in which a rule threw is made good by the first sweep at or after
  the later of 10 s after its reading was stored and the end of the failed pass: at most that plus
  the 30 s interval. A pass that ran to its end and recorded nothing, because its record failed to
  write or because it read no enabled rule, keeps its claim for 60 s
  (`AlertEvaluationWatermark.MaxSkipWindow`), so the sweep takes the reading up at most 60 s plus
  the 30 s interval after the claim; a rule enabled after the pass is evaluated by its save. A
  write's pass still running in the same process holds its claim too, so a later rule of that pass
  is decided when the pass reaches it, and the sweep cannot take the reading until 60 s after the
  claim. A process that starts reads the record, so a
  reading evaluated before the restart is not evaluated again.
- The claim keeps the sweep's pass and the write's pass on a reading from both running in one
  process. A write's pass still running in another process past the grace is evaluated a second
  time; the transition lock re-reads the tracker and the timers and drops the stale decision, so the excursion
  opens once and its opening is dispatched once (§7).
- A reading that makes some rule throw on every pass keeps its tenant evaluated, every enabled rule,
  on each sweep until the rule stops throwing, the next reading arrives, or the reading is more than
  1440 minutes old. The orchestrator logs each failing rule on each pass, and the evaluator logs a
  pass that throws before it ends on each run.
- The sweep logs a reading it evaluated once per process, and only once its pass has run: as
  information when the tenant has no record yet, which is the first sweep of each tenant after the
  record begins, and as a warning when the record names another reading.

What stays uncovered: the record names readings only. A lost evaluation of a rule save (the process
ended between the save and its evaluation, or the shutdown timeout cut it off) leaves the rule to the
next reading and, when it is wall-clock, the sweep. A lost evaluation of a write that moved
another fact (a pump snapshot moving `iob`, say) is made good by the next reading's evaluation, or,
when the newest reading itself was never evaluated, by the sweep's pass, which reads every fact
afresh; with neither, a rule that reads no clock waits for the next reading. The record holds the
reading's stored trend rate. A reading with none takes a rate derived from the nearest earlier
reading (§4), so a backfilled earlier reading can change that rate and leave the key unchanged:
when the backfill's evaluation is lost, a `rate_of_change` or `trend` rule over the derived rate
waits for the next reading. A wall-clock rule is evaluated by the sweep as §5.1 and §5.3 say.

State spans, trackers, sleep sessions and Do Not Disturb windows are written by stores outside
the V4 repositories, and each of their writes announces its record type once it has committed: a
write, delete, purge or retire on its own context after its save, and one run on a caller's unit
once the unit's owner commits. An alert excursion an evaluation opens or closes announces too, and
evaluates nothing: the record-change subscriber hands no write made in the scope of an evaluation or
of the sweep to the scheduler, so the engine never evaluates its own writes. A person's
acknowledgement announces its excursion and evaluates the rules that read `active_alerts`. The
engine's other alert writes announce nothing: a notice excursion, an owed close and a test fire. So
beside an acknowledgement, a rule that reads `active_alerts` is evaluated by the next reading and,
when wall-clock, by the sweep.

### 5.3 Next change

Every evaluation (§7) reports `next_change_at`: the earliest instant strictly after `now`
at which an evaluation from the state this one left (sustained timers and tracker) can do
anything other than repeat this one's root truth and leaf log with no transition but
`continues` and no auto-resolve, if every context fact stays as it was and only `now`
advances. The one fact it does not take to stand still is the target range, whose next move the
context names (`TargetRangeHoldsUntil`, §4). It is absent when no such instant exists.

It is a **lower bound**: nothing observable changes at a tick before it, and nothing need
change at it. Reporting earlier than necessary is allowed; later is a bug. It is on the
engine's time resolution, the 100 ns tick: a change that falls between two ticks is
reported at the earlier tick when that is after `now`, and at the first tick after `now`
otherwise, which is also the report when the only change due is already due (a
hysteresis window that has closed, below). So it is always strictly after `now`. An
instant past 9999-12-31T23:59:59.9999999Z, the last a .NET host can hold, is reported as
absent.

It is the minimum of the contributions of every node of the body and, while auto-resolve
is enabled and the tree is present and evaluable, every node of the auto-resolve tree
(the trees §5.2 reads), whether or not an excursion is open, plus the tracker's. A node
contributes whatever its siblings hold: a child's change moves the leaf log and timers
even when the root does not. Containers contribute only through their children, except
`sustained`.

| Node | Contribution |
|---|---|
| `signal_loss`, `staleness`, `site_age`, `sensor_age`, `tracker_age`, `loop_stale`, `loop_enaction_stale`, `time_since_last_carb`, `time_since_last_bolus`, `time_since_last_fluid` | The first instant the elapsed time since the anchor, computed exactly as evaluation computes it (§1.3), changes the comparison: where it reaches the bound for `<` and `>=`, where it passes it for `<=` and `>`, both for `==`. |
| `alert_state`, `pump_suspended`, `override_active`, `do_not_disturb`, `pump_state`, `state_span_active`, `sensor_state` with `for_minutes` | On the active side, with the span or alert present (for `sensor_state`, a listed state with a `since`), the first instant it has held for `for_minutes`; for `pump_state` over an unrecognised mode that is where the leaf turns from false to unknown. |
| `sustained` with a run (including one started by this evaluation) | The first instant `minutes` have passed since the run's start, whatever its child returned. The start can be before the evaluation that set it (§3), so this can be well before `now + minutes`; once passed it contributes nothing. Without a run, only what its child contributes. |
| `threshold`, `rate_of_change`, `trend`, `glucose_bucket`, `glucose_change`, `glucose_count`, `glucose_extreme` with their fact present (the newest reading's value for a windowed leaf), the sensor not reported other than ok, and the reading fresh (§3) | The instant the reading goes stale: where the time since its arrival passes the rule's freshness bound, so arrival `+ bound` on the tick grid, and the next tick when that is `now`. |
| `predicted`, `eventual_glucose` whose limit names `latest_glucose`, with the reading present, the sensor not reported other than ok, and the reading fresh | The instant the reading goes stale, as for `threshold`. |
| `eventual_glucose`, `carbs_required` with the determination and its value present, and the determination fresh (§3) | The instant it goes stale: `At + bound` on the tick grid, as for a reading. |
| `time_of_day` | The next instant the wall clock in the resolved zone (§4) reads `from` or `to`. An edge inside a DST gap is the instant the gap ends; an edge inside a fold is both instants it is read and the fold itself, where the wall clock steps back over it. |
| `day_of_week` | The next local midnight in the tenant zone, with gaps and folds as for `time_of_day`. |
| `threshold`, `rate_of_change`, `trend`, `glucose_bucket`, `sensor_state`, and a leaf whose limit names `latest_glucose`, with a sensor state whose `until` is after `now` | That `until`, where the state lapses (§4). |
| `glucose_bucket`, and a leaf whose limit names `target_low` or `target_high`, with `TargetRangeHoldsUntil` after `now` | That instant, whatever the leaf reads now. |
| Tracker in `hysteresis` | The instant its window closes (§6.1), or, once that has passed, at once. This holds for an evaluation the rule held (§6.4) as well. |
| A body with a clear margin above `0` (§3) whose evaluation closed the excursion | At once. The next evaluation reads the plain limit, and can answer false where this one read true: an auto-resolve that closes an excursion the body held by its margin leaves a rule whose next evaluation, read closed, finds the body false and re-arms. An opening adds nothing: the next evaluation reads the root at least as true (§3), so it continues. A margin changes nothing else: a value leaf contributes no instant with or without one, and the open flag moves only on a tracker transition. |
| Tracker held, its bound not yet reported | `HeldSince + HOLD_BOUND` (§6.4), measured as §5.4 measures an anchor, or, once that has passed, at once. With every fact frozen the root stays unknown, so the hold goes on to its bound. |
| A repeat pending (§6.5.7): the rule has `renotify` and the excursion is active, unacknowledged, unsnoozed and not silent, with its clock running | `renotify_from + interval_minutes`, where the next interval repeat is due, or, once that has passed, at once. |
| Every other kind | Nothing: with the facts frozen it cannot move. `predicted` offsets are given in the context (§4). |

A leaf unknown because its anchor is more than 5 minutes ahead of `now` contributes
`anchor - 5 minutes`, where it becomes known (§5.4); a `sustained` timer and a hysteresis start
ahead contribute the same instant. A `signal_loss` or `staleness` leaf with no reading history
measures from the rule's `enabled_at` (§3), so it contributes `enabled_at` plus its bound like any
anchor, and a host can
pre-arm that instant for a sensor that has never sent a reading. A leaf without an anchor, or
whose guard holds it constant (a `has_ever_*` flag false, a `tracker_age` threshold held back at
recording whose start is not beyond the tolerance ahead), contributes nothing, so an unknown leaf
contributes nothing (a fact arriving is not a clock event; an unknown leaf whose anchor is
known contributes as a known one: `pump_state` with `is_active` and `for_minutes` over an
unrecognised mode, §3, moves from false to unknown there), as does a
comparison that has already flipped for good (an elapsed time grows only). A stale reading
does not become fresh, so a leaf already unknown by staleness, or by an absent fact,
contributes nothing. Each flip is
found by searching the comparison evaluation makes, so the decimal rounding of §1.3 moves
it with the truth it changes: a fractional bound can hold before the exact instant it
names. A negative elapsed time (before a scheduled `tracker_age` event) truncates toward
zero, so it flips within the tick before the bound and is reported at that tick.

A host may schedule its next evaluation of a rule at `next_change_at`, or pre-arm what that
evaluation would deliver, instead of evaluating on a timer, as long as no fact the rule
reads moves without an evaluation of the rule (§5.1). Any evaluation of the rule, by any
path, replaces the value; a rule edit drops it. The replay driver (§8) steps a rule at it and
does not report it.

The backend's sweep waits for it only for a wall-clock rule every fact of which (§5.2) has an
announcing write for every write that moves it and does not move with the clock: `glucose`,
`aps`, `transmitter`, `sensor_state`, `aps_determination`, `device_ages` and
`glucose_series` (`ContextFactWrites.SweepMayWaitFor`). `aps_determination` moves with an APS snapshot write, which
announces itself; it goes stale at an instant the engine reports as a next change, so it does not
move with the clock. `device_ages` moves with a device event written, deleted or restored, and with
deduplication changing which copy of a site change or sensor start reads show, each of which
announces itself (§5.2).
`sensor_state` moves with a reading (one with no value is `no_value`) and with a sensor state report
written or deleted, each of which announces itself, as does a purge that deletes one; a report's
lapse is its `until`, which the engine reports as a next change, so it does not move with the
clock. It waits only while
the newest canonical reading is usable, the one a write's evaluation measures, and the context
carries the glucose facts the recorded value was computed from. A glucose reading deleted, edited
or recomputed, or re-picked by deduplication, moves those facts, so the sweep then evaluates. An
evaluation that failed or was dropped, after a write of another of those facts, leaves the rule
waiting until its recorded next change or the next reading, whichever comes first.

Every other wall-clock rule keeps the 30 s cadence:

- `insulin`, `carbs`, `pump`, `predictions`, `uploader` and `time_zone` move with the clock whatever
  announces: insulin and carbs on board decay, the reservoir estimate depletes by the basal
  delivered, a forecast ages, an uploader's battery level stops being recent (§4), and the calendar follows the tenant's local time. A profile
  activation, a therapy settings write and a change of the patient's timezone (a patient record save
  that leaves it as it was announces nothing) each announce a move of `time_zone`.
- `target_range` is moved by a target-range schedule, a profile activation, a therapy settings
  write or a change of the patient's timezone, each of which announces itself, and with the clock at
  each schedule boundary. The engine reports the boundary the context names, but a failed read of the
  range names none, so a wall-clock rule that reads the range (a `glucose_bucket`, or a limit that
  names `target_low` or `target_high`) never waits, and the next run reads the range again. A rule whose
  limit is a number or names `latest_glucose` reads only `glucose` and `sensor_state` for it. A rule
  over the range that is not wall-clock is evaluated at the boundary (§5.1); when the read failed, at
  the next reading.
- `state_spans`, `trackers`, `sleep` and `do_not_disturb` announce every write (§5.2) and move with
  the clock: a span, a run, a session or a window ends, and one recorded ahead starts, at an instant
  the context does not carry, so the engine reports no next change for it.
  A window's schedule is read in the tenant's zone, so a profile activation, a therapy settings write
  and a change of the patient's timezone announce a move of `do_not_disturb` too.
- `active_alerts` has writes that do not announce, and the ones that do evaluate nothing (§5.2).

A held evaluation (§6.4) records its next change like any other: the value is read from the
state the evaluation left, which is the state it found with its hold's start, and it is keyed by
the context's glucose facts, so a reading arriving moves the key and the sweep evaluates. The
value reaches the hold's bound, so the sweep evaluates the rule there even with no reading. A
rule never evaluated before has state after its first held evaluation (§6.4), so its next change
is recorded too. Apart from that, the sweep evaluates any enabled rule whose hold has lasted
`HOLD_BOUND` and is not yet reported, whatever it reads, so a rule it does not evaluate on the
clock reaches the bound as well.

### 5.4 Anchors ahead of the clock

`now` is the host's clock. An anchor comes from an uploader or a device whose clock can be wrong,
or from the host's own clock before it was stepped back. One function decides how far ahead of
`now` an anchor may be. With `ahead = anchor - now`:

- `ahead <= 0`: the elapsed time is `now - anchor`, as §1.3 measures it.
- `0 < ahead <= 5 minutes`: the elapsed time is **zero**. An anchor exactly 5 minutes ahead is
  within the tolerance; one a tick further is not. This covers ordinary skew between clocks.
- `ahead > 5 minutes`: the elapsed time is **not known**, so the comparison is **unknown** (§2.4),
  and the evaluation reports the anchor (below).

The rule applies to every comparison of `now - anchor`:

| Anchor (`fact`) | Read by |
|---|---|
| `last_reading_at` | `signal_loss`, `staleness` |
| `enabled_at` | `signal_loss`, `staleness` with no reading history (§3) |
| `latest_timestamp` | the glucose freshness of §3, when the context has no `LatestReceivedAt` |
| `last_aps_cycle_at`, `last_aps_enacted_at` | `loop_stale`, `loop_enaction_stale` |
| `last_site_change_at`, `last_sensor_start_at` | `site_age`, `sensor_age` |
| `active_trackers` | `tracker_age` over a **duration** instance |
| `last_carb_at`, `last_bolus_at`, `last_fluid_at` | `time_since_last_carb`, `time_since_last_bolus`, `time_since_last_fluid` |
| `active_alerts` | `alert_state` `for_minutes` |
| `active_pump_suspension`, `active_override`, `active_do_not_disturb`, `active_pump_modes`, `active_state_spans` | `for_minutes` on `pump_suspended`, `override_active`, `do_not_disturb`, `pump_state`, `state_span_active` |
| `sensor_state` | `for_minutes` on `sensor_state`, from the state's `since` |
| `aps_determination` | the freshness of `eventual_glucose` and `carbs_required` (§3) |
| `sustained` | a `sustained` run's start (§3) |
| `hysteresis_started_at` | the tracker's hysteresis window (§6.1), including a start adopted from `UpdatedAt` |
| `held_since` | the hold's bound (§6.4) |
| `updated_at` | the tracker's last decision, which a held evaluation reads to tell whether its hold is continuous (§6.4) |
| `watched_until` | the start of a gap under an acknowledged excursion (§6.5.8), where beyond the tolerance reads as over the bound, not as unknown |

Two instants are meant to be ahead of `now` and are exempt, so their elapsed time is negative
until they pass: a **scheduled** (event) `tracker_age` instance's time, and `LatestReceivedAt`.
The arrival is the host's own record of when it stored the reading, and replay reads a reading
stored after its tick as fresh there (§8), so an arrival after `now` is fresh (§3).

`enabled_at` and the first four state instants are written from the host's clock, and `watched_until`
is never after the `now` it was written at, so they are ahead of `now` only when that clock went back, or when two hosts' clocks differ. The rule treats them as
any anchor.

`active_pump_modes` holds one start per active span, and a `pump_state` leaf judges the start it
reads (§3): the later start of the mode it names, or with none, the earliest unrecognised one. An
entry for another mode, ahead of the clock or not, is not read by the leaf and is not reported.

What each kind does beyond the tolerance follows from the leaf being unknown:

- Under `hold` a rule whose root it makes unknown is held (§6.4): an open excursion stays open,
  and nothing opens. Under `met` it is read as true, so such a rule fires for as long as the anchor
  is beyond the tolerance; under `not_met` as false. A host must tell someone (below). A reading
  dated beyond the tolerance never reaches the engine from a host that selects as §4 says, so
  `signal_loss` and `staleness` measure from the readings that did arrive.
- A glucose reading whose freshness runs from its timestamp is not known to be fresh, so the four
  judged leaves read unknown, as for a stale reading.
- A duration `tracker_age` instance whose threshold is held back (§3) reads unknown, not false,
  while its start is beyond the tolerance ahead, and the start is reported. From `start - 5
  minutes` the start is within the tolerance and the threshold is held back, so the leaf is false.
- A `sustained` run whose start is beyond the tolerance ahead returns unknown and is kept: the run
  neither completes nor breaks on that evaluation. Within the tolerance it reads zero elapsed,
  which is false, since `minutes > 0`. A run starts at or before `now` (§3), so only one started
  before the host's clock went back is ahead; an instant a child reports ahead of `now` starts its
  run at `now`.
- A hysteresis window whose start is beyond the tolerance ahead does not close on that evaluation,
  by the tracker or by the sweep's `CloseElapsedHysteresisAsync`. Within the tolerance the start
  reads as `now`, so the window closes.
- A held evaluation reports a stored `UpdatedAt` beyond the tolerance ahead. The hold it starts
  counts from `now`, once (§6.4).

The engine cannot tell a forward step of the host's clock from time passing: a timer, a window or
a bound that a step jumps past completes at once, as it would had the time passed. No rule here
guesses at one.

**Report.** An evaluation reports `clock_anomaly`: each anchor it read beyond the tolerance, by
the name in the table, with how far ahead of `now` it was, the furthest when two instants share a
name. It is absent when there is none, so an evaluation that reads no such anchor has the output it
had before this rule. The `evaluate` result and the `evaluate_node` response carry it; the replay
output does not.

**Next change.** A leaf unknown by an anchor beyond the tolerance becomes known when `now`
reaches `anchor - 5 minutes`, with every fact frozen, so it contributes that instant (§5.3), and
from there it contributes as a known leaf.

**Host.** The backend tells the tenant's owner by an in-app notification (`ClockAnomalyNotice`),
one per tenant and fact, under its own source. It is raised when an evaluation pass reports a fact
beyond the tolerance, or when the reading selection of §4 skips a reading, and archived only once
the fact is no longer ahead of `now` at all: for the reading, once no stored reading is ahead. So a
device clock a few minutes more than the tolerance fast raises it once and keeps it. A fact that
leaves the context (a span that ended, a rule that no longer reads it) is not observed again, so
the notification keeps the instant the fact was ahead to and is archived once `now` passes it. The
notification is reported after the evaluation it comes from, and a failure to write it never stops
an evaluation. Instants the
host writes from its own clock (`enabled_at`, `sustained`, `hysteresis_started_at`,
`held_since`, `updated_at`, `watched_until`, `active_alerts`) are logged, not notified: the owner cannot set the host's clock.
For a pump mode with no span open at `now`, the host also sends the soonest open span of that mode dated up to the
tolerance ahead of `now`, as §4 selects a reading, since a device's clock usually dates it. It holds back a span dated
further ahead. A live pass that reads pump modes reports a span that starts further ahead, open or closed, as the reading
selection reports a reading, under the fact `active_pump_modes`. A pass reads pump modes when a rule reads `pump_state`,
or reads the suspension while the pump snapshot is fresh. The notification is raised for the latest start ahead and
archived once no stored pump-mode span that has not ended starts ahead of `now`. A span that is removed archives it at
the next such pass. A tenant with no such pass is not told. The host judges a span against the instant it chose the
spans at, so a span is either sent or reported. A closed span dated ahead is never sent.
With no override in force at `now`, the host also sends the soonest override dated up to the tolerance ahead that a
device status wrote (its metadata `collection` is `devicestatus`), open or with an end after its start, since an
uploader's clock dates it. It looks among every copy of the override, because Loop reports one override as a treatment
and as a device status, and deduplication can hide the device status copy behind the treatment one. A live pass that
reads the override (a rule reads `override_active`) reports such an override that starts further ahead, whether or not another override is in force,
under the fact `active_override`, as it reports a pump-mode span. An override written any other way is a plan and is
held back until its time, as are the spans of every other category, and is never reported. A v4 request that sets
`collection` to `devicestatus` on its own override makes the engine read it up to 5 minutes early, and one dated
further ahead raises the notification. Replay sends only the spans open at its tick and reports nothing.

---

## 6. Excursion state machine (`ExcursionTracker`)

Per-rule persisted state: `{State, ActiveExcursionId, UpdatedAt,
HysteresisStartedAt, AwaitingRearm, LastExcursion, HeldSince}` with states `idle | active |
hysteresis`, and the open excursion's acknowledgement and snooze (§6.5).
A rule numbers its own excursions 1, 2, ... in the order it opens them: opening one takes
`LastExcursion + 1` and records it as `LastExcursion`, so an excursion is identified by its rule
and that ordinal, and no counter is shared between rules. A state restored without
`LastExcursion` reads it as the active excursion's ordinal, or 0. Rule input: `OnUnknown`
(§6.4). One evaluation whose root is known, or
read as known by `OnUnknown`, = one `ProcessEvaluationAsync(ruleId, conditionMet,
autoResolveMet)` call, where `autoResolveMet` is read only while the rule awaits re-arm
(§6.3). Such a call ends any hold: it clears `HeldSince`. An evaluation the rule holds makes no
such call (§6.4), except from its hold's bound. **Every call**, regardless of transition, decides
`state.UpdatedAt = now`. The host persists a decision only when it changes another field: the
readers of `UpdatedAt` are the hysteresis-start adoption below, and the decision that adopts it
persists the start, and the hold bound of §6.4, whose reaching decision persists it. While the
rule is held, nothing but the evaluation that reaches the bound moves `UpdatedAt`: a close of an
elapsed window (§6.1) and a force-close (§6.2) leave it as it is. A stored state string naming none of the three states, `confirming` among them,
is read as `active` when the row holds an `ActiveExcursionId`, so that excursion goes on to
close, and as `idle` otherwise, so the rule can fire again; its hysteresis start and re-arm
flag (§6.3) are dropped. Every operation reads it so.

| State | met | Result |
|---|---|---|
| idle, awaiting re-arm | true, and `autoResolveMet` | None (§6.3) |
| idle, awaiting re-arm | false, or not `autoResolveMet` | clear `AwaitingRearm`, then as idle below in the same call |
| idle | false | None |
| idle | true | open excursion `LastExcursion + 1` → **active**, emit `ExcursionOpened` |
| active | true | `ExcursionContinues` |
| active | false | → **hysteresis**, `HysteresisStartedAt = now` (state and excursion row), emit `HysteresisStarted` |
| hysteresis | true | → **active**, clear `HysteresisStartedAt`, emit `HysteresisResumed` (same excursion) |
| hysteresis | false | expiry check (below). Expired ⇒ close excursion → **idle**, clear `HysteresisStartedAt`, emit `ExcursionClosed(reason: hysteresis)`, or `hold-bound` when the hysteresis began at or after the hold's bound (§6.4); else None |

### 6.1 Hysteresis expiry

`expired = now >= HysteresisStartedAt`, with a start ahead of `now` read by §5.4: within 5
minutes it is `now`, beyond that the window does not expire on that evaluation. The start is the
instant of the evaluation that entered hysteresis and does not move until the excursion resumes
or closes, so the excursion closes on the first false evaluation after the one that entered
hysteresis. A rule sets no wait of its own: there is no stored column for one, and a rule that
waits before it clears wraps its condition in `sustained`. A re-entry (a true evaluation)
resumes the same excursion; the next false evaluation starts a fresh window.

State persisted before `HysteresisStartedAt` existed has none while in hysteresis. Both
engines adopt that state's `UpdatedAt` as the start, once, and persist it.

A host must also expire windows when no evaluation arrives. The backend sweep
(`CloseHysteresisWindowsAsync`, every 30 s) asks the tracker to close each excursion in
hysteresis whose window has elapsed (`CloseElapsedHysteresisAsync`), without evaluating
the condition. A window is therefore at most ~30 s late. The window's end is the
tracker's contribution to `next_change_at` (§5.3).

### 6.2 Force-close

`ForceCloseAsync(ruleId, reason)` (used by auto-resolve, manual close, rule disable): if
the tracker has an `ActiveExcursionId` (any state), close the excursion, reset to idle
(clearing `HysteresisStartedAt`), emit `ExcursionClosed(reason)`; otherwise None. The
reset sets `AwaitingRearm` exactly when the reason is `auto` and the state was `active`
(§6.3). `GetActiveExcursionIdAsync` returns the
id only in `active`/`hysteresis` states.

A host closes the excursion of a rule after it saved the rule as off, so a failure between the two
leaves the excursion open, and an evaluation reads only rules that are on. The backend sweep
(`CloseDisabledRulesAsync`, every 30 s) closes each excursion that a rule that is off still holds,
with the same reason (`rule_disabled`), and then releases what it silenced (§6.5.6). The close of a rule that
was turned off (`CloseDisabledAsync`) is written only while the rule, read under its transition
lock, is still off: a rule turned on again before it keeps its excursion. When
another process moves the rule between active and hysteresis as it is closed, the close is decided again.

A delete removes the excursion with the rule, so the excursion of a rule that is deleted is closed
first, whether the rule is on or off. The delete then takes the rule's transition lock, holds it to
its commit and reads the excursions again. While one is open, or its close is not finished, it lets
the lock go and closes again; after five closes it fails and the rule stays. While an alert is being
sent it waits, for at most 5 seconds, so that the send finds the excursion ended and tells the
clients. A send that is still running then is not told that its alert ended, also
when its alert opened late in the 5 seconds. An open excursion that is not the
active one of the rule's tracker state is resolved too, since no close of the rule ends it. An
evaluation that waited for the lock finds no rule and opens nothing. A notice about the rule (§1.4)
is resolved with the close; one that is recorded after it goes with the rule.

### 6.3 Re-arm after auto-resolve

An auto-resolve can close an excursion whose condition still holds: the resolve tree is
evaluated after the tracker on every evaluation (§7 step 5), including the one that opened
it. Without a guard the next evaluation would open a new excursion and dispatch again, and
since wall-clock rules are evaluated every 30 s against the newest reading (§5.1), that
would repeat for as long as both trees hold.

So an auto-resolve close from `active` (the last evaluation found the condition true)
leaves the rule idle with `AwaitingRearm` set. While it is set, every evaluation also
evaluates the auto-resolve tree, before the tracker, at the same `auto_resolve` root and
against the same timers as the post-tracker pass (§7 step 5), so a `sustained` inside it
keeps its first-true instant and keeps running. An evaluation that finds both the condition
and the auto-resolve tree true opens nothing. The first that finds either false clears
`AwaitingRearm` and carries on as an idle evaluation: a true condition then opens in that same evaluation, so a relapse — the condition still holding while what
resolved it no longer does — alerts at once. An auto-resolve that is disabled, absent,
malformed or cannot be evaluated reads as false and re-arms. Only a known false re-arms: an
auto-resolve tree that is unknown keeps the hold as a true one does (the tracker's
`autoResolveMet` is then true), and an evaluation the rule holds (§6.4) keeps it whatever the
tree.

Nothing flips while both trees hold, so evaluations against one stale reading (§5.1) stay
quiet. An auto-resolve tree that flaps while the body holds re-arms on every false
evaluation, so each flip back and forth opens and dispatches again. Wrapping the tree in
`sustained` damps that.

An auto-resolve close from `hysteresis` (the last evaluation found the condition
false) does not set `AwaitingRearm`, nor does any other close reason. A manual close while
the condition holds re-opens on the next evaluation, once.

The host clears `AwaitingRearm` when a rule's condition, glucose freshness bound (§3),
auto-resolve configuration or enablement changes: the hold was taken against the rule as it
was when the auto-resolve closed it. For the same reason a host drops a tracker decision made
against a rule whose condition, glucose freshness bound, auto-resolve configuration or
enablement changed after the evaluation read it:
checked under the rule's transition lock, which the edit also takes, so an evaluation that
loaded the rule before an edit cannot set a hold the edit cleared.

State persisted before `AwaitingRearm` existed has none and reads as armed.

### 6.4 Unknown root

A rule's `OnUnknown` says what an unknown root (§2.4) means to the tracker. It is one of
three words, stored as a string; any other word is an error in the `evaluate` envelope:

| `OnUnknown` | An unknown root is |
|---|---|
| `hold` (default) | held: the tracker is not advanced |
| `met` | read as true, then exactly as a known true root |
| `not_met` | read as false, then exactly as a known false root |

A **held** evaluation makes no `ProcessEvaluationAsync` call before its hold's bound (below).
State, the open excursion, `HysteresisStartedAt`, `AwaitingRearm` and `UpdatedAt` stay as they
were (an `UpdatedAt` ahead of `now` aside, below), and the transition is `none`. It records one thing: **`HeldSince`**, the instant the
current hold began. The first held evaluation of a hold sets it to `now`; held evaluations after
it keep it; the first evaluation whose root is known, or read as known, clears it (§6), so a rule
whose `OnUnknown` is `met` or `not_met` never has one. A rule never evaluated before has, after
its first held evaluation, a state that records only the hold: idle, no excursion, `LastExcursion`
0, not awaiting re-arm, `UpdatedAt` and `HeldSince` that evaluation's `now`; it still reads as on
its first evaluation to `sustained` (§3). A state stored before `HeldSince` existed has none, so a
hold already in progress counts from the first held evaluation after the upgrade, never from an
earlier instant guessed from other fields.

The one other thing that still moves is time: an excursion in hysteresis whose window has elapsed
closes, as `CloseElapsedHysteresisAsync` closes it (§6.1); that window was started by a known
false and does not depend on this evaluation. `UpdatedAt` is left alone, by that close too, so a
state restored from what a held evaluation left evaluates as the continuous one does: its readers
are the hysteresis-start adoption of §6, which reads it only in hysteresis without a start, which a
held evaluation never makes, and the bound below.

So an open excursion whose fact disappears or goes stale (§3) stays open under `hold`,
neither continuing nor entering hysteresis, until the bound (its acknowledgement does not outlast a
gap of more than 30 minutes, §6.5.8), and a rule whose fact has never
arrived opens nothing; under `not_met` the first closes through hysteresis as it would on a false
reading. Leaf timers follow the `sustained` rule of §3 whatever `OnUnknown` says. Auto-resolve (§7
step 5) still runs on a held evaluation: a known true auto-resolve tree closes the excursion, and
an unknown one does not.

**The hold bound.** `HOLD_BOUND` is 24 hours, one constant of the crate
(`excursion::HOLD_BOUND`, exported to hosts as `nocturne_alerts_hold_bound_ms`); no rule or tenant
sets it. A hold reaches it at the first held evaluation at which `now - HeldSince >= HOLD_BOUND`,
measured as §5.4 measures an anchor (a `HeldSince` beyond the tolerance ahead does not reach it).
That evaluation is a tracker decision:

- it reports `held_too_long: true`, and sets `UpdatedAt = now`. A held evaluation reports it only
  while `UpdatedAt < HeldSince + HOLD_BOUND`, so it is reported once per hold: a later evaluation
  of the same hold finds `UpdatedAt` past the bound, and a new hold, with a later `HeldSince`, is
  reported again at its own bound;
- with **no open excursion**, nothing else changes: the rule stays idle and held, its re-arm is
  kept, and it is reported, not closed. A hold with no excursion never ends on its own;
- with an **open excursion** (active or in hysteresis), the root is read as **not met** from the
  bound on, exactly as a known false root, on this and every later held evaluation of the hold:
  the excursion enters hysteresis there and closes as §6 says. A close from a hysteresis that
  began at or after `HeldSince + HOLD_BOUND`, which only the bound can begin, has close reason
  `hold-bound`, whether an evaluation or the sweep's `CloseElapsedHysteresisAsync` closes it. A
  hysteresis begun by a known false before the hold closes with `hysteresis` as before.

After the bound the rule is idle and held: the root is still held, so it opens nothing, and the
hold is not reported again. The hold ends at the first known root, which clears `HeldSince`; a
true one then opens a new excursion at once.

**A hold an older engine wrote over.** A host can run an engine that does not record holds between
two that do (a rollback, then an upgrade again). That engine leaves a stored `HeldSince` in place
while it decides the rule, so a later held evaluation would read a hold that did not last. While
held, this engine leaves `UpdatedAt` at or before `HeldSince` (the first held evaluation of a rule
with no state sets both to the same instant; of a rule with state, `UpdatedAt` is from an earlier
decision) until the evaluation that reaches the bound sets it to that instant, and from then on the
state is never `active`, since only a known root, which ends the hold, makes it active again. So a
stored state with `HeldSince < UpdatedAt < HeldSince + HOLD_BOUND`, or with `UpdatedAt >= HeldSince
+ HOLD_BOUND` that is `active`, was written after the hold began by an engine that does not record
holds. A held evaluation reads it as no hold, and its hold starts at `now` as a first held evaluation
(no report, no read as not met), and a close from hysteresis reads it as no hold.

**A decision ahead of the clock.** A host clock that went back can leave `UpdatedAt` ahead of
`now`. A hold started then would have `UpdatedAt` after `HeldSince`, which reads as written over,
so each held evaluation would start the hold again until `now` passed `UpdatedAt`. So the held
evaluation that starts a hold also sets `UpdatedAt = now` when it is ahead. The state is then one
this engine writes, the held evaluations after it keep the hold, and the bound is reached at that
evaluation's `now + HOLD_BOUND`, not at `UpdatedAt + HOLD_BOUND`. Every held evaluation whose
stored `UpdatedAt` is beyond the tolerance ahead reports it as `updated_at` (§5.4). Once a hold
starts and sets it to `now`, the hold's later evaluations do not; a hold already running (its
`UpdatedAt` at or before `HeldSince`) or past its bound when the clock goes back keeps the stored
`UpdatedAt`, and its held evaluations report it until `now` is within the tolerance of it.

Known limit: when the older engine wrote nothing after the hold began (an alert that stayed active
and true writes no decision), the stored state is the same as a real hold and is trusted. No rule
based on elapsed time separates them, since a host that does not evaluate across the bound (a phone
that sleeps) must still reach it on its next evaluation. After a rollback past the release that
added holds, clear stored holds before upgrading again.

This fails in a stated direction. An alert held open is closed at 24 hours although its condition
may still hold: an alert that nobody can clear except by disabling the rule is worse than a late
close, and the report is what tells the person. It never closes before 24 hours of unbroken hold,
and a hold that a host does not evaluate at its bound is reported, and closed, later, never
earlier.

**Host.** The backend persists `HeldSince` on `alert_tracker_state` with the rest of the tracker,
and with it the facts of the last held evaluation that changed them (`held_facts`), which the rule
and active-alert responses show. The report is a notice built on the one of §1.4: a marked
excursion row (`alert_excursions.held_since`, the hold it is for), recorded owing its dispatch
(`opened_owed_at`, §7) by the alert sweep for every enabled rule whose stored state shows a reported
bound, dispatched once through the rule's own channels at its severity behind the same Do Not
Disturb gate, with no glucose value and nothing to acknowledge, of payload kind `held` (no open
excursion) or `held_closed` (an excursion open at the bound). The sweep resolves it once the hold
it is for is over (the rule's `HeldSince` is no longer that instant) or the rule is no longer
enabled, so a rule disabled while held is never sent one and a rule enabled again while still held
is told again; every query over `alert_excursions` excludes it through `AlertExcursionQueries`. The
sweep also evaluates every enabled rule whose hold has lasted `HOLD_BOUND` and is not yet reported,
so a rule that reads nothing on the wall clock reaches the bound with no reading.

**A forecast the host refuses.** The host's server-side forecast refuses to run while a therapy
setting it needs is not set (a `MissingTherapySetting`, such as the insulin action time or the
sensitivity), so a `predicted` leaf goes unknown as for any absent forecast and the rule holds. The
host does not wait for the bound to say why: the alert sweep asks which setting is missing
(`IPredictionService.MissingSettingAsync`, the forecast's own rule) for every tenant with an enabled
rule whose body, auto-resolve tree or snooze conditions read `predicted`, and sends each such rule a
notice of payload kind `forecast_off` naming the setting (`MissingSetting`, by its wire name) on the
notice row of §1.4, versioned by the setting. A rule whose body cannot be true while the forecast is
unknown, whatever its other leaves read under the three-valued logic of §2.4, cannot fire. Its notice
goes at the rule's severity behind the Do Not Disturb gate as `unevaluable` does. Any other goes at
`info` and never through Do Not Disturb, as `partly_unevaluable` does, since its other leaves still
decide it. The rule editor shows the same split, from the same reading of the tree (`POST
/api/v4/alert-rules/forecast-use`). The sweep resolves the notice once the setting is set, the missing
setting changes (and sends the new one), the rule no longer reads `predicted`, the forecast service is
no longer registered, or the rule is no longer enabled. Too few readings, or any refusal that is not a
setting, sends nothing. While that notice stands and owes no dispatch, a hold whose only held fact is `predictions` is not
sent the held notice, which would name the same cause again; the hold, and the close of an open alert
at the bound, go on as for any hold. Once the notice is taken back, a hold that goes on is sent the
held notice as any other is. A public share is not told the setting: the therapy settings are in no
share category, so every one reads as not set there.

**A state past its longest run.** For every enabled rule whose body, auto-resolve tree or smart-snooze
conditions in use read an `Exercise` or `PumpConnectivity` state, the alert sweep asks whether the key is
overrun (§3), whatever the rule's root is. A rule that reads one is sent a notice of payload kind
`open_state` on the notice row of §1.4, versioned by the category and by whether the rule can still alert
(`OpenState`), so one is sent for each category, and a new one when the rule goes silent. A rule
whose body cannot be true while the overrun keys are unknown cannot alert, so its notice goes at the rule's
severity behind the Do Not Disturb gate, unless `on_unknown` is `met`. Any other goes at `info` and never
through Do Not Disturb. The sweep resolves the notice once no key of the category that the rule reads is
overrun: the state got an end, or a later one started. While it stands and owes no dispatch, a hold whose only held
fact is `state_spans` is not sent the `held` notice, as for the forecast above, nor is one that waits for
both causes while both notices stand. A hold that closes an open alert is always sent `held_closed`.

A notice about a rule that a Do Not Disturb scope covers stays owed, whatever its kind: each sweep asks the
gate again, and sends the notice on all its channels once no scope covers it. One that is taken back before
that is never sent.

**A rule the host cannot read.** A stored rule whose condition type, severity or scope class names
no member is not evaluated at all, so no evaluation, auto-resolve or hysteresis close (§6.1) moves
its open excursion, and the host keeps it alarming. Its hold is counted from its unevaluable notice
(§1.4) for that version of the row: once the notice has stood for `HOLD_BOUND`, the sweep
force-closes the excursion (§6.2) with close reason `hold-bound`, only while the row, read under the
rule's transition lock, still cannot be read. A row fixed before then keeps its excursion;
a row that changes to another unreadable value starts a new notice and a new count.

### 6.5 After an excursion opens: acknowledgement and snooze

The engine owns what happens to an open excursion once it has opened: whether it is acknowledged,
whether it is snoozed, and what a snooze that lapses does. Hosts only deliver. Every host's
acknowledgement and snooze go through one entry point (`tracker_act`; `nocturne_alerts_tracker_act`
in the C ABI), and a host stores only the lifecycle an action returned.

#### 6.5.1 Lifecycle fields

The tracker state carries three more fields, on the crate's `TrackerState` and on the wire tracker:

| Field | Wire | Meaning |
|---|---|---|
| acknowledged at | `acknowledged_at` | The excursion's first acknowledgement; absent while unacknowledged |
| snoozed until | `snoozed_until` | The snooze's end, exclusive: snoozed while `now < snoozed_until` |
| snooze count | `snooze_count` | Snoozes and extensions so far, one count for both; the wire omits it at 0 |

They describe the open excursion only. Opening an excursion starts them empty, and every close
(hysteresis expiry, force-close, the closes of §6.4) clears them, so nothing carries from one
excursion to the next, but for the answer of §6.6. A restored state keeps them only while it holds an open excursion
(`active` or `hysteresis`); restored onto an idle rule they are dropped. The evaluation and tracker
entry points carry them through unchanged, and only `tracker_act` changes them, but for the
acknowledgement that a long gap ends (§6.5.8) and the answer that worse glucose ends (§6.6). An action never moves `updated_at`.

#### 6.5.2 Actions

`tracker_act` takes one rule's tracker, `now` and one action. A refusal is a transition, not an
error: the response is `ok` with `transition.type = "refused"` and a `refusal`, and the tracker comes
back unchanged.

| Action | Fields | Outcome |
|---|---|---|
| `acknowledge` | none | `acknowledged`, recording `now`. Already acknowledged: `none`, keeping the first instant |
| `snooze` | `minutes` (a whole number from 1), `client_configuration` | `snoozed`: `snoozed_until = now + minutes`, count + 1, replacing any snooze in force. `refused` with `snooze_limit` when `snooze_count >= maxCount` |
| `snooze_lapsed` | `client_configuration`, `condition_type`, `condition_params`, `readings`, `conditions` | The lapse decision of §6.5.4 |
| `repeat` | none; the request's `renotify` | The interval repeat of §6.5.7: `renotify` with `interval: true` when one is due, else `none` |

With no open excursion every action is `refused` with `no_open_excursion`. An open excursion in
hysteresis can be acknowledged and snoozed. A host that keeps who acknowledged keeps it with the
first instant, so acknowledging an acknowledged excursion changes neither, and acknowledge-all does
the same per excursion. A snooze without `minutes`, with `0` or with a negative number, and a
snooze whose end falls outside the supported instant range, are errors: a zero-minute snooze would
count against `maxCount` and lapse at once.
`malformed_policy: true` on the response says some field of the action's snooze policy could not be
read and took its default.

#### 6.5.3 Snooze policy

The policy is the `snooze` section of the rule's `client_configuration`, sent as the stored JSON
text or as an object. It is read per field: a field of the wrong kind takes its default alone and
marks the policy malformed, so one bad field never discards the others. Absent, `null` or blank is
the default policy; text that is not JSON, or a `snooze` that is not an object, is the default
marked malformed; a root that is not an object, or has no `snooze`, is the default.

| Field | Reads | Default |
|---|---|---|
| `smartSnooze` | a boolean | `false` |
| `smartSnoozeExtendMinutes` | a whole number from 1 | 10 |
| `maxCount` | a whole number from 0 | 3 |
| `conditions` | a list, or `null` | none |

`conditions` is none when absent, `null` or an empty list, configured when a list holds at least
one condition, and unreadable (and the policy malformed) when it is anything else. `maxCount` caps
the one count manual snoozes and automatic extensions share, so the total time an excursion can be
silenced is bounded however it was silenced. The web app's `defaultClientConfig()` mirrors these
defaults. `snooze_policy` (`nocturne_alerts_snooze_policy`) returns the policy as the engine reads
it, for a host that validates or shows it.

#### 6.5.4 The lapse decision

`snooze_lapsed` with no snooze, or before `snoozed_until`, is `none`. A lapsed snooze is extended or
ended, by the first of these that applies:

1. `smartSnooze` off: ends (`smart-snooze-off`).
2. `snooze_count >= maxCount`: ends (`max-count`).
3. `conditions` unreadable: ends (`conditions-unreadable`), rather than fall back to the trend gate,
   which would extend on a basis nobody configured.
4. `conditions` configured: the host evaluates them, and the engine extends when they are met
   (`conditions-met`) and ends when they are not or are unknown (`conditions-not-met`,
   `conditions-unknown`). A lapse sent without `conditions` is `conditions_needed` and changes
   nothing; the host evaluates them and sends the lapse again with `met`, `not_met` or `unknown`.
   The engine asks first because the evaluation records sustained state, so a lapse that ends for
   another reason never evaluates them.
5. Otherwise the trend gate below: extends when recovering (`trend-recovering`), ends otherwise
   (`trend-not-recovering`, `trend-insufficient-data`, `trend-not-applicable`).

An extension is `snooze_extended` with its reason: `snoozed_until = now + smartSnoozeExtendMinutes`,
count + 1. An end clears `snoozed_until` and keeps the count. It is `renotify` with its reason when
the excursion is active and unacknowledged, and `snooze_ended` with its reason and a `quiet` of
`hysteresis` or `acknowledged` otherwise, which sends nothing.

The snooze conditions are evaluated as one `composite{and, conditions}` node through the normal
node dispatch with `CurrentPath = "snooze"`, against a context built as an evaluation's is (§4), with
the newest canonical reading's glucose facts (`LatestValue`, `TrendRate`) only while it is at most the
default glucose freshness (§3, 12 minutes) old. A newest reading with no value is `no_value` from its
start, however fresh the value before it. In both cases `threshold`, `trend` and `glucose_bucket`
leaves read unknown and the snooze ends. A late dispatch (§7) and a re-notification are built from the
same context, and a re-notification with no value carries the time it is sent. Assembling that context is the host's
(§9).

**Trend gate.** It applies to `threshold` rules only, and reads the side of the limit the rule
alerts on from its operator: `<` and `<=` below, `>` and `>=` above, `=` neither. A
`condition_params` that does not read as a current-schema `threshold` payload (§1.4), with any issue
at all, is not applicable, as is every other rule. Its points are the `readings` with a glucose
value (`mgdl` above zero): a sensor-error or warm-up reading is not a point. It compares the newest
point, which must be at most the default glucose freshness old, with the points closest to 5 and 10
minutes before it, each within ±2.5 minutes inclusive (a point exactly 2.5 minutes from a slot's
centre is in it), the later one winning when two are equally close; both must exist, or the data is
insufficient. Points at one instant are settled against extending, so the order they are sent in
never matters and a duplicate never shows more recovery than either point alone: the newest is the
one further out of range (the lower below, the higher above), and a slot's the one nearer range (the
higher below, the lower above). In mg/dL, exactly and
strictly greater, it is recovering when below: a rise over 5 minutes > 4 or over 10 minutes > 10;
above: a fall over 5 minutes > 1 or over 10 minutes > 2 (xDrip's `trendingToAlertEnd`, on
wall-clock spans rather than reading counts). A host fetches the readings since
`now - snooze_trend_history` (`nocturne_alerts_snooze_trend_history_ms`, 24.5 minutes: the
freshness bound, the long slot and its tolerance) and sends them in any order.

#### 6.5.5 A lapse's re-notification

A `renotify` is work the host owes, as an opening is (§7). The backend ends the lapsed snooze in the
write that records the start of the re-notification (`renotified_at`) and holds the excursion's
opening owed, and only while the snooze still holds the lapse the decision read, so of two runs
deciding one lapse one sends; it sends after that write, and the sweep finishes a run that dies
after it as an owed opening. An extension is written under the same condition, and only while the
readings it was decided from are still the newest stored, which the sweep reads again just before the
write; with a newer one the snooze stays lapsed for the next sweep. Do Not Disturb, a
rule disabled or unreadable, and building the payload stay with the host and gate the send, not
the decision: a re-notification they stop ends the snooze without sending. A run that dies before
the write leaves the snooze lapsed for the next sweep, which decides it again; so does a decision or
an extension write that fails, and one that keeps failing keeps the snooze lapsed and is counted as
an engine error.

#### 6.5.6 `supersedes`

`supersedes` is declared on the higher rule, as a list of rule ids. A rule is **silent** while any
open rule supersedes it, directly or transitively: the rule is reached from an open rule along
`supersedes`, and the rules in between need not be open. Two kinds of open rule silence nothing:

- **A less severe rule.** An open rule never silences a rule more severe than itself (`info`, then
  `warning`, then `critical`). The severities compared are those of the open rule and the silenced
  one; the severity of a rule in between is not read.
- **A muted rule.** An open rule whose alert Do Not Disturb kept from being sent told nobody, so it
  silences nothing. A rule it would have silenced then meets Do Not Disturb itself: it is sent when it
  gets through, and muted when it does not. An open rule with no channel that reaches anybody now is
  muted too, whatever was sent before, until one works again.

An open rule that is not muted still silences when it was acknowledged or snoozed, since a person
answered it, and when it was sent before Do Not Disturb began, since a person was told. So does a
rule in hysteresis that was itself silent, until it resumes or closes. The engine knows no channels:
the host judges them and sends the rule as muted.

The host never decides silence. It sends the data, `supersession`: every rule's stored `supersedes`,
keyed by the rule that declares it; `severities`, the severity of each rule; `open`, the rules with an
excursion open (active or in hysteresis); and `muted`, the rules of `open` whose alert Do Not Disturb
kept from being sent, until it is sent, and those with no channel that reaches anybody. The backend
reads the second from the channels as they are at each decision and stores nothing: a channel counts,
at whatever level it starts, while it is active in the state the alert pages show
(`AlertChannelStates`) and the bot reaches its platform and was heard from in the last 2 minutes. A
channel on Nocturne Relay counts whatever the relay does, since the fallback channels carry its alert.
When the members a channel goes to cannot be read, no silence begins or ends, and a rule that has
only such channels silences no alert that opens meanwhile. In-app counts as any other
channel does, so only for a rule that has such a channel. A rule without an entry in `severities` is
compared with none. The engine reads a rule that no open rule reaches as not silent. It names the open
rule that silences: of several, the one the fewest steps away, then the most severe, then the lowest
id (`superseded_by` in the response of `evaluate`, `tracker_process` and `tracker_act`).

Validation refuses an edit that lets a rule supersede a more severe one, directly or through other
rules, whether it changes the relation or the severity of either rule. A severity that the host sets
itself (a tracker's threshold, a setup preset on an adopted rule) is not refused. A pair stored that way,
or before this check existed, stays in the store, does not stop an edit that leaves it, and silences
nothing, so the more severe alert it held silent is released by the next check.

Validation keeps cycles out of the store, and the engine does not rely on it. A rule is silent only
when an open rule reaches it and it does not reach that open rule back: the rules of one cycle (one
strongly connected component of the relation) never silence each other, whether one of them is
open or all are. An open rule outside the cycle that reaches it silences every rule in it. A host
serialises the check and the write of a rule's relations per tenant (`supersedes` and the
`alert_state` references of §3 under one lock), so two saves cannot each add one half of a cycle.

The tracker carries one more lifecycle field, `silenced_since`: since when the engine has found the
open excursion silent, present only while it is. A close clears it as it clears the fields of
§6.5.1.

**Opening.** `evaluate` and `tracker_process` take an optional `supersession` (with the tracker's
`rule_id` for `tracker_process`). An excursion that opens while its rule is silent opens all the
same, with `silent: true` on the result and `silenced_since = now`: it has its instance and is in
the active lists, and the host settles its opening without sending it. Any other opening clears
`silenced_since`. A host that evaluates a batch evaluates a rule after every rule that reaches it
through `supersedes` and adds an opening in the batch to `open`, so the openings it silences on the
same reading open silent.

**The `supersession` action.** `tracker_act` with `supersession` and the tracker's `rule_id`
decides the silence of an open excursion against the current open set:

| Silent now | `silenced_since` | Outcome |
|---|---|---|
| yes | absent | `silenced`, recording `now` |
| no | present, in hysteresis | `none`, keeping `silenced_since` |
| no | present, active | cleared, then the first that applies: `silence_ended` with `quiet` `acknowledged` when acknowledged, `snoozed` when snoozed (lapsed or not), else `renotify` with `released: true` |
| otherwise | | `none` |

A release in hysteresis waits for the excursion to leave it. If the excursion resumes, the same
action on it is the release above, once. If it closes, the close clears `silenced_since` and
nothing is sent.

A snooze in force when the silence ends leaves the re-notification to its lapse, so the alert is
not sent twice. A `snooze_lapsed` may carry the same `supersession`: a lapse that would re-notify
while the rule is silent is `snooze_ended` with `quiet` `superseded` and records
`silenced_since`, so its release re-notifies; a lapse that re-notifies clears `silenced_since`.

**Host.** A release or a lapse that Do Not Disturb covers sends nothing, and mutes an alert that was
never sent. While an alert is silent nothing is sent for it: its opening is settled without a send,
a lapse ends quietly, its pending deliveries expire and its alarm clears. It stays in the active
lists, marked silent. A host runs the `supersession` action for each open excursion of a rule that
another rule supersedes, and for each that is silent, whenever the open set may have changed or a
held release may be due: after an opening of a rule that declares `supersedes`, after an evaluation
pass that closed an excursion or resumed one from hysteresis, after a rule is retired, and in every
sweep after every pass that can close or resume an excursion, so a check a run did not finish, a
relation an edit changed and a channel that stopped or works again are acted on. `silenced`
and `silence_ended` are written only while the excursion still holds the silence the decision read,
so of two runs one acts. A release that sends is written only while the excursion is open and
not acknowledged, and its alert not snoozed, as the decision read them: one that an acknowledgement or a snooze
overtook sends nothing and leaves the silence for the next check to end quietly. A release's `renotify` is owed work as a lapse's is (§6.5.5): the write that
clears `silenced_since` records the re-notification and holds the opening owed, and the same gates
stop the send. A lapse's `renotify` likewise ends the snooze only while the excursion still holds the
`silenced_since` the lapse read, absent included: a lapse that a silence overtook sends nothing and
leaves the snooze lapsed for the next resume to decide.

The alarm's timeline records a silence and its end, each in the write that stores the change:
`superseded` at `silenced_since`, with the name that the rule the engine named had then, and
`supersession_ended` when a release or a lapse that re-notifies clears the silence. A close ends the
alarm and records no end of its silence. `superseder_unheard`, with the name of the open rule, says why
an alarm that is not silent was not silenced: the engine names a rule for it only when the rules
whose channels reach nobody are not sent as muted. It is recorded once, until the alarm is silenced or
released or another rule is named.

A check reads the open set and then writes, so a silence it stores can land after the higher rule
closed, when that close's own check has already run. The next sweep releases it: such an alert stays
silent for at most one sweep interval (30 seconds) after the rule that silenced it closed.

Silence covers the whole lower rule even when it has channels the higher lacks. Acknowledgement
and snooze do not carry from the higher excursion to the lower one; acknowledge-all covers both.

Preset linking runs each time a rule is created from a preset, and links by the stored `preset`
marker of the tenant's rules, even when the user has edited such a rule or removed its link since. It
leaves out a link that would let a rule supersede a more severe one.

#### 6.5.7 `renotify` and escalation

A rule may declare `renotify`: how often an open alert that nobody answers is sent again, and the
level each repeat reaches. A rule without it repeats nothing, which is every rule until its owner
gives it one: presets declare none, and no stored rule is given one.

```json
{ "interval_minutes": 15, "steps": [{ "after": 2, "level": 1 }, { "after": 4, "level": 2 }] }
```

`interval_minutes` is a whole number from 1 to 1440. `steps`, absent or `null` for none, holds at
most 9 steps, each with `after`, a whole number from 1, and `level`, a whole number from 1 to 9, both
strictly increasing from step to step. Anything else is an error: `validate` reports each problem
under the scope `renotify` (`field_missing`, `invalid_field`, `out_of_range`, `not_increasing`,
`too_many`, `unknown_field`, `not_an_object`), and `evaluate`, `tracker_process` and `tracker_act`
refuse an envelope whose `renotify` is invalid. The level after `count` interval repeats is the
`level` of the last step whose `after` is at most `count`, and 0 before the first step. The bounds
are one set of constants of the crate (`renotify::MIN_INTERVAL_MINUTES`, `MAX_INTERVAL_MINUTES`,
`MAX_STEPS`, `MIN_STEP_AFTER`, `MIN_LEVEL`, `MAX_LEVEL`), exported to hosts as
`nocturne_alerts_renotify_limits`; a host serves them to an editor rather than copying them.

**Lifecycle.** The tracker carries two more lifecycle fields, cleared on open and close as those of
§6.5.1 are:

| Field | Wire | Meaning |
|---|---|---|
| repeat count | `renotify_count` | The excursion's interval repeats so far; the wire omits it at 0 |
| repeat clock | `renotify_from` | The instant the next interval repeat is counted from; absent while the excursion has no clock |

The clock runs from the last notification the person was sent for the excursion. An opening that is
not silent starts it at the opening (`evaluate` and `tracker_process` take the rule's `renotify` for
this). A silent opening (§6.5.6) is not a notification, so a silent excursion has no clock until its
release. An opening that Do Not Disturb holds still starts it: the engine does not know about
delivery. The host moves it when that alert is sent after all (§7). Every re-notification moves it to `now`. Hysteresis pauses it: no interval repeat is due in
hysteresis, and a resume moves the clock to the resume when that is later than the last
notification. A rule without `renotify` has no clock. A rule that gains `renotify` while its
excursion is open, active, unacknowledged, unsnoozed and not silent has no clock either: the first
`repeat` that sees the policy starts it at `now` and reports nothing, so the first repeat is due one
interval later. There is one clock, the engine's: a host stores `renotify_from` as the engine returns
it and sends it back, and never computes it.

**The repeat.** A repeat is due at `renotify_from + interval_minutes`, inclusive, while the excursion
is active, unacknowledged, unsnoozed (no `snoozed_until`, lapsed or not: a lapsed snooze leaves the
next send to its lapse) and not silent. `evaluate` with the rule's `renotify` reports it as
`result.renotify`, and `tracker_act` with the `repeat` action and the request's `renotify` reports it
as its transition. A due repeat counts: `renotify_count + 1`, the level read from the new count, and
the clock moved to `now`. While a repeat can come due, its instant contributes to `next_change_at`
(§5.3), so a phone host can sleep until it.

**Re-notifications.** Every `renotify` transition carries its cause and, when above 0, its count and
level: `interval: true` for a repeat, `lapse` with the lapse reason for a snooze lapse (§6.5.4),
`released: true` for a release (§6.5.6), `after_gap: true` for an acknowledgement that a long gap
ended (§6.5.8) and `worse: true` for an answer that worse glucose ended (§6.6), which both start the count again. Only interval repeats advance the count. A lapse and a
release re-notify at the current level without advancing it, since a snooze is attention and a
release is not neglect, and both move the clock. `tracker_act` takes the rule's `renotify` for those
actions too; without it they re-notify at level 0. Acknowledgement stops repeats and escalation for
the excursion while it lasts, and a new excursion starts at count 0, level 0. `alert_state` chains keep working, but
they are not the escalation mechanism.

**Host.** The engine decides when and how loud; the host decides how to deliver. A phone host maps a
level to volume or critical override. The backend gives each channel a `from_level`, 0 by default and
at most the highest level of the rule's steps: a send at level L goes to the channels whose
`from_level` is at most L, so a send at a higher level goes to every channel at or below it, not only
the new ones. The opening is level 0, and so is every send of a rule without steps, so the backend
refuses to save a rule that has channels and none at level 0: its opening would reach no channel.
That check holds only at the save, since a channel stops sending later (its member loses access, or
its stop passes). So a send at level L with no channel at or below L that sends goes to the channels
at or below the lowest level above L with one that does, and the payload keeps level L. A channel
that goes to a member, sent while the members cannot be read, is not known to have stopped, so the
send does not pass it; a mute is one member's, and does not send the alert higher. An alert screen
(a `device_action` to a TV) gets the alert at its own level but does not count as a channel that sends,
since it can be off or in an empty room. The no-channel
row of a send is left only when no channel at any level sends. The payload
carries the level, and on a re-notification its `cause` (`interval`, `snooze_lapse`, `release`, `gap`),
mapped from the transition's flags in one place, so webhooks and Home Assistant see both. A notice
that a rule cannot be evaluated or waits for data goes to every channel.

An enabled rule none of whose level-0 channels sends, while a channel at a higher level that a
notice goes to (any but a `device_action`) does, is told so through its channels, on the notice of
§1.4: a payload of kind `no_level_zero_channel`, at `info` severity and never through Do Not
Disturb, as `partly_unevaluable` is, since the rule still fires. It is versioned by the rule's level-0 channels that send, which is none, so it is resolved
once one sends again and sent again at the next loss. It stands beside the rule's other notices. A rule that becomes unreadable has this notice resolved, since its channels can no longer be
judged.

The backend stores the engine's clock in the excursion's `renotify_from`. Its evaluations send the
rule's `renotify` only with a tracker that has no active excursion, so the engine starts the clock of
the excursion it opens and the opening stores it. Every later write that moves the clock stores the
one the engine returned. Three of them compare: a lapse and a release write it only on the branch
that sends, inside the update that compares the snooze or the silence they read; a repeat compares
`renotify_from` with the value it read and moves it first; and the start of a missing clock writes
only while `renotify_from` is null. The resume from hysteresis does not compare: it writes under the
rule's evaluation lease, and while an excursion is in hysteresis nothing else moves its clock (a
repeat and a clock start require no hysteresis, a lapse in hysteresis is quiet, and a release in
hysteresis keeps the silence). Its evaluation tracker carries none of the other lifecycle
a repeat reads, so the backend takes repeats from the sweep, not from evaluations. Each sweep, after
the supersession check, runs `repeat` for every open excursion of a condition that is neither
acknowledged nor silent, of an enabled rule with `renotify`, with the stored clock. When the engine
starts a missing clock, the sweep stores it, only while the excursion still has none, and owes
nothing. A due repeat is owed work, as a lapse's and a release's re-notification are (§6.5.5): one
write moves the clock and records the count, the level, the cause and the start of the send
(`renotify_count`, `renotify_level`, `renotify_cause`, `renotified_at`) and holds the excursion's
opening owed, and only while the excursion is still open, active, unacknowledged and not silent and
the rows still hold the clock, the count, the send and the snooze the decision read, so of two runs
one sends, and an acknowledgement that lands after the read leaves nothing recorded or sent. The send comes after the write, and the sweep finishes a run that dies after
it as an owed opening, delivering at the stored level with the stored cause, even if the rule's steps
were edited since. The owed delivery rule holds per level: a rerun sends what the latest send left
without an answer among the channels at its level. A rerun picks the level it sends at again, as
delivery does, and settles as failed, without a provider call, every pending row it does not send.
The reason is `The channel was muted` when any channel of the row is muted for the excursion (by the
same test the send uses to skip a muted channel). Failing that, it is `The channel was removed from
the rule` when a channel of the row is owed and another row answers it, which is an extra row of a
duplicate channel that a rule save dropped. Otherwise it is `Level n became reachable again` for the
level n it sends at, which covers the row of a channel above that level and a row whose place
another row of the same type and destination already answered. The pending row of a channel that is
no longer among the rule's channels is settled with the reason `The channel was removed from the
rule`. A rule save writes a channel over the stored one of its type and destination, which keeps its id,
and deletes a channel it does not name. One added again later has a new id, so a channel is also known by
its type and destination: the row of a deleted channel is a row of every channel that now holds its
type and destination. A delivered or failed one means none of them is owed in the rerun, and a
pending one is reused by the first of them in sort order while the others are not owed, since
channels of one type and destination reach the same place. A row that matches no channel of the rule
is settled as removed. An unmute does not revive a settled row: a later re-notification writes a
fresh row when the channel is owed. A row already delivered, failed or expired is left alone, and a
report of the send that lands first keeps its outcome. A lapse and a release record their level and
cause in their own writes the same way. Each of the three writes also clears the mark of a send
that Do Not Disturb holds back (`suppression_reason`), as the send after Do Not Disturb does (§7), so the alert sounds in the app and on a clock
face once it is sent.

Do Not Disturb, a rule disabled or unreadable, and building the payload gate the send. For a repeat
they are checked before the write, so a repeat they stop is not recorded: nothing is owed for a send
that will not happen, the repeat stays due, and its level does not climb while nothing is sent. A
repeat is held only when the whole send is: a mute is one member's, and skips only that member's
channels (in-app, and the direct messages of their linked accounts), so a repeat is recorded and its
count climbs whichever channels are muted. Acknowledgement is what stops the rule's repeats for
everyone. A stored policy the engine refuses, as one saved before a limit tightened, skips the repeat
of that rule's excursions, with one warning per rule each sweep; a lapse or a release of that rule
still re-notifies, without the policy: at level 0, and leaving the clock where it was. The sweep asks again every 30 seconds while it stays due,
and logs nothing above debug for a repeat that waits. The backend has no throttle that stops a send:
the device-action throttle limits only the live nudge, never the alert.

#### 6.5.8 A long gap ends the acknowledgement

An acknowledgement says that somebody knows of the alert and watches it. Nobody can watch through a
gap in the readings. So when an acknowledged excursion's rule had nothing usable to be judged on for
**more than 30 minutes** (`LONG_GAP`, one constant of the crate, exported to hosts as
`nocturne_alerts_long_gap_ms`; no rule or tenant sets it), and the first evaluation that can judge it
again finds its condition still true, the acknowledgement ends and the alert is sent again. A gap of
30 minutes or less changes nothing.

**The acknowledgement ends, not the excursion.** The excursion keeps its ordinal and its start, so
the history has one line, a host has one episode to escalate, and there is no "resolved" message for
a condition nobody saw resolve. A close and a new opening on one evaluation would give two of each.
The excursion is then as any unacknowledged one: it can be acknowledged, which counts afresh, and
snoozed. An excursion that was not acknowledged is left alone: nobody quietened it, and its repeats
(§6.5.7) are what sends it again.

**What a gap is measured from.** The tracker carries one more lifecycle field, on the wire
`watched_until`, present only while the excursion is acknowledged and cleared as those of §6.5.1 are.
What it holds depends on what the rule's body reads:

| The body reads | A gap runs from | To |
|---|---|---|
| a judged glucose leaf (§3, glucose freshness), `predicted`, or a limit from `latest_glucose` | the newest usable reading the rule was last judged on, by the reading's own time | the time of the usable reading it is judged on now |
| none of those, but `eventual_glucose` or `carbs_required` | the same, of the loop's determination (its `At`) | the same |
| none of those | `HeldSince` (§6.4), the first evaluation that could not judge the rule | `now` |

- A reading is **usable** when it has a value, is fresh by the rule's bound and its sensor's state is
  ok or absent, as `threshold` reads it, and the host received it at most 30 minutes after it was
  taken (`LatestReceivedAt`, below). An instant after `now` is read as `now`.
- The start of the hold is not the measure for glucose. The hold starts only once the last reading is
  stale, so the bound would come 12 minutes late by default and a rule could move it; and a `hold`
  rule over readings alone is not evaluated in an outage at all (§5.1), so there may be no hold to
  measure. Forecasts carry no time of their own (§3), and are built from the readings.
- A rule that reads no glucose gets no gap from the glucose stopping. It has one only where it was
  held. An evaluation that did not happen is no evidence that its facts were missing. A rule that
  reads the time since data stopped (`signal_loss`, `staleness`), and nothing in the first two rows,
  is such a rule: the outage is what it watches. Nor does one whose `on_unknown` is `met` or `not_met`:
  it is never held, since its author said what a missing fact means, so missing facts are an answer and
  not a gap.
- An evaluation whose root is unknown moves nothing, whatever `on_unknown` makes of it. Nor does one
  that knows its root without a usable reading (or determination) where the rule has one of the first
  two rows, as when `signal_loss` holds an `or` true through an outage.
- With no `watched_until`, a gap in the first two rows runs from the acknowledgement. That is an
  acknowledgement no judged evaluation has followed yet, or a state stored before the field existed.
  In doubt the alert is sent: an old state of a rule in the first two rows that has been acknowledged for
  more than 30 minutes is sent once more, on the first evaluation after the upgrade that finds its
  condition true.
- The acknowledgement itself must be more than 30 minutes old by `now`. Somebody who acknowledged the
  alert inside the gap, knowing there were no readings, is not told again until as long has passed.

**The evaluation that ends the gap.** On an evaluation whose root is known, after the tracker and the
auto-resolve (§7), with an excursion open and acknowledged:

| Gap over the bound | Root | Outcome |
|---|---|---|
| no | true or false | `watched_until` moves to the time judged now (glucose, determination), or clears |
| yes | true | the acknowledgement ends |
| yes | false | `watched_until` keeps the start of the gap, so a resume (§6) finds the same gap and ends the acknowledgement; a close ends it with nothing sent |

Ending clears `acknowledged_at`, `watched_until` and `renotify_count`, and the result reports
`acknowledgement_ended: true`. The excursion is active, since the root is true. The alert is sent
again, as a `renotify` with `after_gap: true` (§6.5.7) at level 0, unless one of these holds:

- it is **snoozed**, lapsed or not. A snooze has an end the person chose, and it still ends there. A
  gap does not shorten it, and its lapse sends the alert, which it does now that nothing is
  acknowledged;
- it is **silent** (§6.5.6). The higher alert is open and answers for its own gap. The release sends
  the lower one, for the same reason.

The level is 0 and the count starts again because nobody has left this alert unanswered yet; its
escalation is the opening's. Its repeat clock starts at `now` when the rule has `renotify` or the
excursion had a clock. An **auto-resolve** is not touched by a gap: an unknown evaluation neither
breaks nor starts its `sustained` run (§3), and one that closes the excursion on this evaluation wins,
so nothing is sent for it.

A rule that waits on this one being `unacknowledged` for some minutes (§3, `alert_state`) counts them
from the end of the acknowledgement, not from the trigger hours before, so a second person is called
only once the first has had that time to answer. The host sends that instant as `UnacknowledgedSince`.

**Readings that arrive late.** A reading that fills the gap before the rule is judged on a newer one
ends it by its own time: judged at 12:00, then at 12:33 on a reading of 12:20, the gap is 20 minutes.
When a batch arrives at once, a host evaluates only its newest. So `evaluate` takes `arrivals`, a list
of `{at, received_at}`: the readings with a value that the host stored together with the one it judges, in
any order. A gap is then the longest stretch between two readings in a row. A host sends no other
reading: one that arrived earlier had its own evaluation, and if that did not move `watched_until` the
rule could not be judged on it, so it fills nothing.

A reading counts, in `arrivals` or as the one judged, only if it was received at most 30 minutes after it
was taken: one that came later tells what happened, not what anybody saw. So after an uploader was
offline for 45 minutes its readings fill the gap, and after five hours they do not, in one batch or one
at a time. An outage of up to 60 minutes can be filled so, since its second half arrives in time.
Known limits: an uploader that sends its newest reading first, on its own, ends the acknowledgement
before the readings that would fill the gap arrive; and under a source whose every reading arrives more
than 30 minutes late nothing is measured, so no gap ends an acknowledgement.

A host sends `arrivals` only where the readings can have been on another screen while they were
missing here, as a server's are. A host that receives the sensor itself sends none: a sensor that
hands over its stored readings after it was out of range fills a gap in which that host showed
nothing. A late reading older than the one the rule was last judged on is never judged, so it moves
nothing and sends nothing.

**Restarts and clocks.** `watched_until` is stored state, so a host that restarts in the gap finds it
where it was. The start of a gap (the last reading judged, the hold, or the acknowledgement) more than
the clock tolerance ahead of `now` (§5.4) says that the clock went back, and the length of the gap is
not known: it reads as over the bound, so the alert is sent, and a start stored in `watched_until`
is reported as `watched_until` in `clock_anomaly`. A clock that is put forward lengthens the gap, which
sends it too. Known limit: a clock that ran fast and is put right within a gap shortens it by the
correction, and a gap that then measures 30 minutes or less is not seen.

This fails in a stated direction. A rule that reads glucose and another fact is sent again after a gap
in the glucose even if the other fact alone held it true throughout. An alert sent once too often is
put right with one press; a low that stays quiet because of something somebody did hours before is not
seen at all.

**Host.** The backend stores `watched_until` on the excursion beside its acknowledgement. An
evaluation carries both, with the snooze, the silence and the repeat clock, and what it returns is
written in the transaction of its tracker decision, only while the excursion still holds the
acknowledgement the evaluation read: an acknowledgement that lands meanwhile stands. One is ended only
while the snooze and the silence are those the evaluation read, too, since it counts on their end to
send the alert; otherwise the next evaluation decides again. Ending one also
marks its event on the timeline ended, records the re-notification and holds the opening owed as a
release does (§6.5.6), so a run that dies after the write is finished by the sweep. A member's mute is
that member's acknowledgement: with no acknowledgement for everyone, the first mute is sent as one.
Ending deletes the mutes given more than 30 minutes ago; a later one was given inside the gap and
stands. Known limit: with a mute that stands, the next gap is measured from that mute, not from the reading
that ended this one, so one of 30 minutes or less can send the alert to the others again. Such an alert was never acknowledged for everyone, so the
host keeps its count and its level, and sends it at that level. The readings it sends as `arrivals` are
those stored up to a minute before the one it judges. An acknowledgement the host made itself as it sent an
`info` alert is nobody's, and is not sent.

An answer can reach the backend after the person gave it, with that time as its `givenAt`. When a gap ended an
acknowledgement or a mute of the excursion after that time, sent again or not (a snooze, a silence), the
answer is from before the gap and does not apply: an acknowledge-all leaves the excursion open, and an
acknowledgement or mute of that one alert changes nothing and says so (`sent_again`). An interval repeat, a
snooze lapse and a release end no answer, so they do not count. An answer that arrives just before the
reading that ends the gap is as old as its `givenAt` too: a mute always, and an acknowledgement while there is a
`watched_until` to measure the gap from. An answer is judged and written while it holds the excursion's row, so an
end lands wholly before or after it. Known limit: when nobody had answered the alert before the gap, nothing
measured it, so a late first answer applies.

### 6.6 A temporary basal in doubt

A phone can lose track of the temporary basal and find it again every few minutes. "Low, unless the
temporary basal is over 1 U/h" is then unknown (`ActiveTempBasalUnknown`, §3), and under `hold` a low makes
no sound for as long as that lasts. A rule may carry one more input for a host that prefers the alert:

| `temp_basal_unknown` | An unknown `temp_basal` leaf is |
|---|---|
| absent (default) | unknown, and `on_unknown` decides (§6.4) |
| `not_met` | left aside as below |

Any other word is an error in the `evaluate` envelope. A host that does not send it, and a rule whose body
has no `temp_basal` leaf, evaluate exactly as they do without this section: nothing below is read,
decided, stored or reported.

**Leaving the doubt aside.** When the root is unknown and `on_unknown` is not `not_met`, the body is evaluated once
more from the timers as they were before the evaluation, with each `temp_basal` leaf that is unknown read
as false. A leaf that knows its answer keeps it, so of a temporary basal whose scheduled rate alone is
missing the `rate` leaves still count. Only a **true** second answer under `hold`
stands: the evaluation is then one
whose root is true, `temp_basal_aside: true` says why, and it ends a hold and opens, continues or resumes
as any other. Any other second answer leaves the rule held. So a doubt alone neither raises "high, and the
temporary basal is over 1 U/h" nor ends an alert.

- The leaf log keeps the leaves as they are known, so the `temp_basal` leaf stays unknown in it.
- A `sustained` run that only the second answer began is recorded, whether or not that answer stands: else
  "low for 15 minutes, unless..." would never complete in a doubt. One under an odd number of `not`s is not
  recorded: there a complete run argues against the rule, and "low, unless none has run for 10 minutes"
  would go quiet by a doubt alone. A run the second answer would end goes on.
- The auto-resolve tree is read as always, with the doubt in it. So a doubt never resolves an alert, nor
  re-arms one (§6.3).

**The rest of the rule** is the body with every `temp_basal` leaf read as false, whether it is known or
not, and each `sustained` with such a leaf under it read as its child, since only the temporary basal broke
its run. It is read with the clear margins of an open excursion (§3), and it moves no timer. While the
root is false and the rest is not, the temporary basal alone is what makes the root false.

**An answer that outlasts the temporary basal.** A known basal over the limit ends the excursion. The next
doubt opens a new one, which would sound though nothing changed but the connection. So an answer (an
acknowledgement or a snooze) outlasts that close, on the evidence of a record the tracker carries as
`through_doubt`, one object that a host stores as it is and never reads:

| Field | Meaning |
|---|---|
| `rule` | the fingerprint of the rule as it was judged (below) |
| `at` | the time of the newest usable reading on which the rest of the rule was found true |
| `mgdl` | the glucose of that reading |
| `judged_at` | the `now` of the first evaluation that judged that reading, and never after a later evaluation's `now` |
| `before` | the `judged_at` and `mgdl` of the reading judged before that one; absent when there is none, or when a check failed, an evaluation had no reading, the rule changed or a gap over `LONG_GAP` came between the two |
| `answered_mgdl` | the `mgdl` of the latest answer; absent while there is none |
| `worse` | the glucose got worse since the answer, and the answer has not ended yet; absent when not |
| `broken` | the answer cannot outlast the excursion; absent when it can |
| `answer` | with no excursion open only: the lifecycle fields the closed one had (§6.5.1), but `silenced_since` and `watched_until` |

`tracker_act` that records an acknowledgement or a snooze sets `answered_mgdl` to the glucose of the newest reading
that had been judged (`judged_at`) by the time it was given, and clears `worse`. It leaves `broken`, since the low can have ended under the first answer. That is `mgdl`, or `before` for one that reached the host after the next reading was
judged. One given before both sets `worse`, since what the person saw is not known. An extension of a
snooze is no answer of a person and sets nothing. The next evaluation sets
`answered_mgdl` for an answer that a host stored without `tracker_act`. A host that itself acknowledges an alert that nobody
answered, as an `info` one, does not send `temp_basal_unknown` for its rule.

An evaluation takes these steps in this order: the root, with the doubt left aside; the rest; the check of the
record; the tracker (§7 step 3); the auto-resolve; the end of an answer by worse glucose; the gap check
(§6.5.8), which then finds nothing acknowledged; the repeat; the record written afresh.

**The check** is made of a record with an answer, open excursion or not. The answer is `worse` when the rest is
true on a usable reading that is worse than `answered_mgdl` (below), however late it arrived (§6.5.8).
It is `broken` when any of these is so:

- the rest is false;
- the rest is true, but without a usable reading, or with no side (below);
- the stretch from `at` to the reading, or to `now` without one, is over `LONG_GAP` (30 minutes), `arrivals`
  filling it as they fill any gap, or the reading itself is older than that, as each one is that did not arrive in time;
- `at` or the acknowledgement is more than the tolerance ahead of `now` (§5.4);
- the fingerprint is another.

`at` and `mgdl` then become those of the reading, where there is one, and `rule` the rule's. Neither mark goes away by
itself: `broken` stays until the record is written afresh.

*While an excursion is open and unanswered*, each evaluation that finds the rest true, on a usable reading and
with a side, writes the record afresh from it. One that does not leaves the last record, `broken` and
without `before`: whoever answers now answers to that glucose. The evaluation that
ends an answer does the same, after it.

*An open excursion that is answered and has no record*, as after a loss, gets one at the check, `broken` and from the reading of that evaluation. So it
outlasts no close, and a fall from there on is told.

*Worse while an excursion is open and answered.* The first evaluation whose root is true, or read as true (§6.4),
with `worse` set ends the answer: the acknowledgement and the snooze are cleared,
`acknowledgement_ended: true` and `worse: true` are reported, and the alert is sent again as after a gap (§6.5.8), its
`renotify` with `worse: true` in place of `after_gap`, at level 0, unless it is silent, whose release sends it. That holds
for every excursion of such a rule, whether or not a doubt opened it, so that what a person is told of a fall
does not depend on the connection. A `broken` record ends nothing by itself: the excursion keeps its answer as §6.5
says, and is still compared.

*A close* through hysteresis, with an answer and a record that is neither `worse` nor `broken`, moves the lifecycle into
`answer`. So does the same close without an evaluation (`tracker_close_elapsed_hysteresis`) and in a held one,
on the record as the last evaluation left it. Every other close (auto-resolve, manual, a rule turned off, the hold's bound)
removes the record, and so does a force-close with none open. A rule turned off and on without one is seen by its
`enabled_at`, which a host that sends `temp_basal_unknown` has to send.

*With no excursion open*, either mark removes the record, and so do two more things: the auto-resolve tree, evaluated in
these evaluations at its own root and with its own timers, being true, since it says that the alert is over; and the end of a snooze with nothing acknowledged.

*The next opening* takes the answer only when the root itself was unknown, the second answer is true, and the rest is true:
only the doubt opened it. The new excursion has its own ordinal and the lifecycle in `answer`, the
result carries `answer_kept: true`, and the host raises it without sending anything, as it settles a silent
one. It starts no repeat clock. `watched_until` starts at the record's `at` when it is acknowledged. A
supersession is decided as for any opening. Any other opening, one with the basal known to be under the
limit or to have ended included, starts empty and sounds.

**Worse.** The body's `threshold` leaves say which way is worse, each read against its widened limit (§3). A
leaf under an even number of `not`s argues for the rule while it is true, about a low with `<` or `<=` and
about a high with `>` or `>=`. One under an odd number argues while it is false, about a low with `>` or `>=`
and about a high with `<` or `<=`. The rule has each side that a leaf argues for now. With none, worse cannot
be told. From the answered glucose `a` to the glucose now `g`, in mg/dL:

| Side | Worse |
|---|---|
| low | `a - g >= 10`; or `g < 54` and `a >= 54`; or `g < 54` and `a - g >= 5` |
| high | `g - a >= 40`; or `g > 250` and `a <= 250` |

A fall of 10 is what the trend gate takes for a real change of a low and not noise (§6.5.4). 54 is where a
low becomes dangerous in itself, so crossing it always counts, and half the fall is enough below it. Noise
around a bound sounds once, not each time: the alert that sounds has to be answered again, and the next
comparison is from the glucose of that answer, which is lower.

**The fingerprint** is the 64-bit FNV-1a hash, as 16 lower-case hex digits, of the compact JSON array
`[condition_type, condition_params, auto_resolve_enabled, auto_resolve_params, on_unknown, glucose freshness in
minutes, enabled_at, severity]`, an absent member `null`, as the crate writes it. Another spelling of the same tree is an
edit, and so is an `enabled_at` a host moves with its clock. Both sound once too often at worst.

**Failure.** A missing record is no record, and neither is one that cannot be read, which is never an error, nor one that
`tracker_process` is given, which has no rule to judge. The next opening sounds, and an open excursion is compared
from the next evaluation on, since what the person answered is not known.

This fails in a stated direction. A rule on glucose buckets, on a forecast or on no glucose sounds at each
doubt, as does one whose answer was given before a record was written or after an evaluation without a usable reading, and one whose auto-resolve tree the
temporary basal itself makes true. An answer that is kept ends after 30 minutes without readings also where
readings that arrive later would have saved the acknowledgement of an open excursion.

---

## 7. Per-evaluation driver sequence (orchestrator contract)

For each enabled rule on each reading (after `RuleReferenceResolver.FilterEvaluable`
drops `alert_state` chains whose parents are disabled/deleted — host-side):

1. Root context: `CurrentRuleId = rule.Id`, `CurrentPath = wire(rule.ConditionType)`, and
   whether the excursion is open (§3, clear margin), read from the tracker state before step 3.
2. `conditionMet` = evaluate the rule tree, then read an unknown root through `OnUnknown`
   (§6.4). For a rule with `temp_basal_unknown`, the steps of §6.6 come in between these.
3. `transition` = tracker.ProcessEvaluation(rule, conditionMet, autoResolveMet). Only when
   the stored state is idle awaiting re-arm, `autoResolveMet` is the auto-resolve tree
   evaluated first, exactly as in step 5, and is true unless the tree is known false;
   otherwise it is not evaluated here. A held root makes no call: it records `HeldSince`, and
   the transition is `none` or the hysteresis close of §6.4; from the hold's bound it reports
   `held_too_long` once and an open excursion reads the root as not met (§6.4).
4. Open/close side effects (instances, delivery, DND suppression, info auto-ack) —
   host-side, out of crate scope, in the order below ("Acting on a transition").
5. **Unconditionally** (even on the same tick as an open), if `AutoResolveEnabled` and
   `AutoResolveParams` non-blank and an active excursion exists, and step 3 did not
   evaluate the tree: deserialise the auto-resolve tree; evaluate it with
   `CurrentPath = "auto_resolve"`; if true, force-close with reason `auto` (unknown does not
   resolve). A malformed
   auto-resolve JSON is skipped silently. An evaluation therefore reads the tree at most
   once; one that re-armed and opened in step 3 found it false. Consequence: a rule whose
   resolve predicate is already true when its body opens produces an open + close pair on
   the same tick, then opens nothing while both trees hold (§6.3).

   Then, with an excursion still open and the root known, the gap check of §6.5.8.

6. `next_change_at` (§5.3) is read from the trees, the context, and the timers and
   tracker as steps 2 to 5 left them.

### 7.1 Held back by another alert

A rule can wait on another alert: "below 70, unless Low is `delivered`". While that alert holds, the body is
false, as it is while the glucose is fine. So that a host can tell the two apart, an evaluation whose root is
false names the alerts the rule waits for (`held_back_by`, their ids in order):

- a candidate is the alert of an `alert_state` leaf that is true under an odd number of `not`s, in the body
  only. A leaf over an alert that could not be read is unknown, and holds nothing back;
- the body is evaluated once more, at the same instant and with the timers this evaluation left, with every such leaf
  over a candidate read as false. Where the root is then not true, nothing is reported: the rule waits for
  more than an alert. That covers a `sustained` around the leaf, whose run has not started;
- of several candidates, those are named without which the root stays not true. Where releasing those is not
  enough, each that would complete it is named too: "not A, or not B" names both, and "not A, and (not B or not
  C)" all three.

It changes nothing: no timer, no transition and no `next_change_at`. The backend records each period in which
one alert holds a rule back (`alert_hold_backs`), from the evaluation that first names it to the first that does
not. The alert sweep ends the periods of a rule that is no longer evaluated: one that is off, or that reads a
rule that is off or deleted.

Evaluation errors in one rule are caught and logged; remaining rules still evaluate. A
rule whose tree cannot be evaluated (§1.4) is skipped before step 2, so it writes no
timers and reports no next change.

**Two processes on one rule.** An evaluation decides from the timers and tracker state it read, and
another process may write either before the decision is stored. The backend compares both under the
rule's transition lock and stores nothing decided from a changed one. A transition in the tracker
state (its state, excursion, re-arm hold or hysteresis start) drops
the decision: the other process acted on the rule. Changed timers, a changed next change or a changed
hold do not say so, as an evaluation that only records one acts on nothing, so the rule is decided
again from what is stored. A close with no evaluation (§6.1, §6.2) is decided the same way, from the tracker state
alone. A rule whose stored state changes so under five decisions in a row is undecided, as
one that threw is. The smart snooze's timers (`snooze`) are read only by its own evaluation, which the
backend runs whole under that lock.

**Stored not-true instants.** A host persists the `not_true` state (or the `clear` ops) each
evaluation returns and sends it back, and it raises every stored not-true instant it reads to
at least the instant it began recording them without interruption, before the engine sees it.
A not-true instant bounds a start (§3) only because every false evaluation after it was
recorded or covered by its lease. A process that did not record (an older image across a
rollback, or any image that ran before this one and lost its writes) leaves a stored instant
older than evaluations that found the child false, and a start taken from it can go back over
them. Raised to the instant this process began recording, the bound is no earlier than any of
those, and a start after a restart is at most the lease past it, which errs later. The host
raises the instant and keeps the path's state: a path left with no state reads as never found
false, and a rule left with no state at all as on its first evaluation, bounded only by
`enabled_at`. The backend captures the instant once per process (`NotTrueRecordingFloor`) and
raises every not-true map it reads through it, for the rule evaluation, auto-resolve and the
snooze alike.

**Acting on a transition.** An `ExcursionOpened` or `ExcursionClosed` is work the host owes,
identified by `(rule, excursion, kind)`. A host MUST:

1. persist the tracker state, the timers and a record that the transition's work is owed in one
   transaction, the record unique by `(rule, excursion, kind)`;
2. then act on it, every step safe to run again: an opening's instance is the one an earlier
   attempt raised, a channel whose delivery is recorded as delivered or refused is not sent
   again, and one with no answer recorded is;
3. then mark the record done, only while it still holds the stamp that run set or took up;
4. on start, and periodically after, act on every record still owed whose last attempt is older
   than a lease, taking it up first so that two workers do not both act on it.

Delivery is at least once: a duplicate alert is acceptable and a lost one is not, so a step that
cannot tell whether it completed runs again. An owed `ExcursionOpened` is marked done without
sending in exactly two cases, since an alert for a condition that has ended misleads; these are the
only places the order favours not sending:

- its excursion has closed, read again under the lock its close's resolution of instances also
  takes, so a close that came first stops the opening;
- its rule is disabled or deleted.

The lock orders the instance against a close, not the sends: a close that lands while the opening
is being sent finds only what existed before the sends. So once they return, an opening whose
excursion has closed owes its close again and runs it once more, unless the same evaluation's
close (step 5) runs next and so after the sends. An owed opening found closed, whether by the
sweep's read or by the instance lock, also runs the close again before it settles: a run that died
after its sends and before that rerun may have left them standing. Every other send ends the same
way, through the one rerun (`IExcursionResolutionHandler.CloseAgainIfEndedAsync`): a snooze's
re-notification, once it is sent, and a notice's dispatch (§1.4, §6.4), whose resolution is its
close. A re-notification owes its excursion's opening from before its send until that rerun is
done, unless the opening is already owed, so the sweep finishes a run that dies as an owed opening.
Its lapsed snooze ends in the same write that owes the opening and records the start of the
re-notification, and only while the snooze is still the one that lapsed, so of two resumes of one
lapse one sends. A run that dies before that write leaves the snooze lapsed for the next sweep, which
decides it again (§6.5.5; a smart snooze may then extend it, only while the lapse and the
readings it read still stand). Owed delivery is judged per send: a rerun sends
what the instance's latest send, the opening or the latest re-notification, left without an answer,
counting only the delivery rows written since that send started. So a re-notification the run lost
is sent again, and a channel that answered it is not. A
notice counts as resolved once its instance is, the step that writes its reason, so the rerun never
resolves it first and without one; a resolution that dies before that step leaves the notice
standing, and its check resolves it again. Ending a notice owes its close, which the sweep finishes
once its instance is resolved. A notice keeps its dispatch owed when it is resolved, until its
dispatch or the sweep settles it, so the sweep runs its resolution again when the run dies first;
the sweep finishes owed work of a notice only once it has been resolved, and a standing notice's
dispatch stays with its own check.

An acknowledgement is not a cutoff: an acknowledge-all made for another alarm must not consume an
alert nobody received. An enabled rule whose stored row cannot be read keeps its opening owed,
taken up again each lease, until one of the two cases applies; its excursion closes at the latest
at the hold bound (§6.4). An owed `ExcursionClosed` is always
finished. A late alert is built from the context when it is sent, and
carries that reading's time. The backend records the work owed on the excursion row
(`opened_owed_at`, `closed_owed_at`), leases it for 2 minutes, clears a stamp only while it still holds
the value the settling run set or took up, and finishes it from the alert
sweep (`AlertSweepJob`), whose first run after a start is the start's pass.

DND suppression of **delivery** (non-critical, non-`AllowThroughDnd` rules while
`ActiveDoNotDisturb != null`) is a dispatch-time decision and stays host-side; the
`do_not_disturb` *leaf* (§3) is in the crate. An instance with a delivery row of its latest send may have reached a
channel, so a late run of that send never records it as silenced by a scope begun since. When
one of those rows has no answer, the process may also have stopped before it sent anything, so the
opening stays owed: each lease asks again, and it is sent once the scope ends, unless every channel has
answered by then or one of the two cases above applies. An acknowledgement or a condition that is no
longer met does not stop it, as for any owed opening. While it is owed, a chat row with no report is not
failed for that: nothing shows that the bot was given it.

A send that Do Not Disturb holds back goes out once it no longer covers the rule: an opening, and the
re-notification due when a snooze lapses, a silence ends (§6.5.6) or a long gap ends an acknowledgement
(§6.5.8). Until then the alert is quiet everywhere, as an opening that was held back is, and its rule
silences no other. Each
sweep looks for one after it has sent the repeats that are due, since a repeat sends the alert itself.
The alert is sent when all of this holds, and otherwise the next sweep asks again:

- its excursion is open and active, not acknowledged, not snoozed and not silent (§6.5.6);
- the rule is enabled and evaluated (§7, first paragraph), and an evaluation now finds its root true
  and does not close it. The glucose in that evaluation is the newest reading while it is at most
  12 minutes old, and is otherwise absent, so a glucose rule waits for a reading that shows the
  condition. A root that is unknown does not count as true, whatever `on_unknown` says;
- the time zone of a scheduled Do Not Disturb could be read, since without it the end is a guess.

For an alert never sent it is the opening's own dispatch, at level 0, and not a re-notification. For one
sent before it is the re-notification that was held back, at its level and with its cause. One write clears the mark
(`suppression_reason`), records the start of a re-notification, holds the opening owed and moves the repeat clock (§6.5.7), when the excursion
has one, to `now`, only while the alert is still as it was read, and the opening is then acted on as above. A rule is asked about
after the rules that supersede it, so a higher alert sent here silences the lower one first.

---

## 8. Replay semantics (the replay driver)

Replay answers "what would these rules have done over this window" with the live state
machine. The driver steps the rule set over a historical window through the per-evaluation
driver sequence of §7 (`engine::evaluate_parsed_rule`, the function the `evaluate` envelope
runs), with the sustained timers and the excursion tracker (§6) held in memory for the call.
It is `replay::replay` in the crate, `nocturne_alerts_replay` over the C ABI, UniFFI and wasm,
and `IAlertReplayEngine` in the backend. The machine-checkable form is
`tests/Parity/AlertEngineCorpus/replay/`, and `live_replay_pairs` checks that over generated
readings, upload delays, facts, Do Not Disturb and rules, `alert_state` pairs among them, replay
opens, holds and closes the excursions the live driver does when it is stepped as a host steps
it, evaluating each reading when it arrives.

**Ticks.** The host gives the driver ticks in time order, each an instant and the context as of
it:

- A **reading** tick at each canonical reading where live evaluated it (below), and one at the
  window's start, which stands for the evaluation of the last reading before the window. Every
  rule is evaluated there, as live evaluates every rule per reading (§5.2).
- With a primary CGM (§4), a **reading** tick also at each reading of it that the canonical read hides, and one
  a millisecond after its newest reading with a value has turned 12 minutes old, when another reading is
  newer: live evaluates the one it falls back to at the next sweep. Replay selects by the CGM that is the
  primary now, as it replays the rules of now.
- A **sample** tick in a gap between readings, every 5 minutes after the last tick until the next
  reading. It is a sweep: each rule's elapsed hysteresis window closes (§6.1), then the rules the
  live sweep evaluates (wall-clock, §5.1) and the rules that read a fact other than `glucose`,
  `time_zone`, `sensor_state` and `target_range` (§5.2) are evaluated. `time_zone` moves between
  readings with the clock, which evaluates nothing live. The host adds a sample tick where the
  context's `TargetRangeHoldsUntil` falls before the next tick, and the rules that read
  `target_range` are evaluated at the first tick at or after it while the reading is fresh, as the
  sweep evaluates them (§5.1).
  A rule that reads only those is not: live
  evaluates it only per reading, so between readings a `sustained` run over its reading cannot
  complete. Replay has no tick for a device-status write: live evaluates the rules that read
  `sensor_state` at a status write (§5.2), and replay sees that status at its next tick.

**Where a reading is evaluated.** Live evaluates a reading when it arrives, which the backend
stores as the reading's `CreatedAt`. Replay tells a late upload from imported history by the
first arrival of the reading's connection, as the connections list attributes it
(`ConnectionKeys`, shared with `ConnectionService`). A reading a credential wrote belongs to that
credential's connection: every grant of a verified app is one connection under its publisher's
software id, every grant of another app one under its client, and a token is its own. A reading no
credential wrote belongs to the connector its data source names, else to that data source or
device, as one key, where the list draws each data source and device of such rows as its own
stream; two devices under one data source then share a first arrival, which errs toward a live
arrival. So an app authorised again, a second login and a new phone under the same app all stay one
connection. A connection's first arrival is the earliest `CreatedAt` among its readings. One grouped
read gives each stream's first arrival
(`ISensorGlucoseRepository.GetStreamFirstArrivalsAsync`), folded into connections and cached per
tenant (`ImportedHistory`); a reading of no connection is compared with the earliest arrival of any
reading.

- A reading dated before its connection's first arrival is **imported history**: no live engine
  saw it as it came. So is one stored further before its timestamp than the clock tolerance (§5.4,
  `RustAlertEngine.ClockTolerance`). It is ticked at its timestamp and sent with no
  `LatestReceivedAt`, so its freshness runs from the timestamp and the gaps in it read stale as
  they would have live. A connection's very first reading counts here too when it arrived after
  its timestamp, so it is replayed early by its upload delay. A different app or a new connector
  opens a new connection, so an outage that ended in a new connection's first upload, its backlog
  dated before that upload, is replayed as imported history and is not shown as the signal loss
  live raised.
- Every other reading is a **live arrival**, however late: a catch-up after an outage, or an
  upload delayed for minutes or hours. It is ticked at its arrival, or at its timestamp when it
  was stored before it within the tolerance, since a tick is never before its reading. It is sent
  with its arrival as `LatestReceivedAt`, so its freshness runs from the arrival (§3), as live
  measures it. An outage live measured to the arrival is measured to it in replay too, so
  `signal_loss` and `staleness` fire over an upload delay, or over an outage a connector caught
  up after, as live raised them.

So:

- Ticks are in the order of evaluation, not of timestamp: a reading uploaded late can be evaluated
  after a newer one. The context at a tick is built from the newest reading by timestamp of those
  evaluated by then, the selection of §4 (`AlertReadings`): a late reading older than the newest
  is evaluated with the newest's context. A reading's trend is derived from the readings before it
  by timestamp (where replay differs from live, below).
- An event's instant is the instant of the evaluation, so the chart draws an excursion that a
  late reading opened at the reading's arrival, after the reading's point by its upload delay.
- The first arrivals are read with the member history clamp lifted (`HistoryClampLiftExtensions`):
  they feed only this classification and no row of them reaches the caller. So a reader clamped to
  the last 24 hours classifies the readings it can see as an owner does, and an outage that began
  before the clamp's edge and ended in a catch-up inside it is shown to it as to the owner. The
  window's readings are still read under the clamp.

**Steps between ticks.** After each evaluation the driver keeps, per rule, the next instant a
host has to act on it if every fact stays as it is:

- A wall-clock rule (`wall_clock::references_wall_clock`) is due at its `next_change_at` (§5.3).
  There it is evaluated against the latest tick's context with only `now` advanced, the periodic
  evaluation of §5.1. The backend's sweep, every 30 s, reaches the same instant up to 30 s later.
- Any other rule is due only while its tracker is in hysteresis, at its `next_change_at`, which
  reaches the window's end. There its elapsed window closes without an evaluation, as
  `CloseElapsedHysteresisAsync` closes it (§6.1). It is due as well while it is held with its
  bound not yet reported, at `HeldSince + HOLD_BOUND`, and is evaluated there against the latest
  tick's context, as the backend's sweep evaluates a hold that has reached its bound (§6.4).
  So a replayed hold reaches the bound as a live one does; a close by the bound is a `closed`
  event, and the result shape is unchanged.

At a step, as at a sample, a due rule's elapsed window closes first and its evaluation follows,
the order of the backend's sweep: a condition true at the instant its window ends opens a new
excursion rather than resuming the closed one. A rule that reads `active_alerts` is also stepped
at an instant where a rule before it in the order opened or closed. Steps fall strictly before the
next tick; at a tick's instant the tick decides. With `until` (the end of the window) the driver
steps on past the last tick up to, not including, that instant; without it nothing is stepped
after the last tick.

**Bound.** Every step is strictly after the one before it (§5.3), on the 100 ns grid. With every
fact frozen a rule changes only where an elapsed time crosses a bound, once each, and at the
calendar edges of `time_of_day` and `day_of_week`, a few a day, so a gap of a day needs a few
steps per rule. A rule due more than `MAX_STEPS_PER_GAP` (1,000) times between two ticks, or
after the last tick, is an error (`StepLimit`), not a result cut short.

**Driver**, given the rules in any order:

- **Order.** Rules are topologically sorted by `alert_state` references (parents first).
  References are read from the `alert_state` leaves of a body that can be evaluated, and only to
  rules in the set. A cycle of references keeps the given order for every rule. Then each
  `supersedes` edge puts the higher rule first, tried rule by rule in the given order, unless the
  higher rule already comes after through the edges kept so far: an escalation that references the
  rule it supersedes runs after it. Two rules with one id are an error.
- **State.** One fresh timer store and one fresh tracker for the whole call; nothing is read from
  or written to persistent state. The tracker reads each rule's
  `on_unknown` (§6.4) and re-arm (§6.3), and the leaves its `glucose_freshness_minutes` (§3), as
  live does. With no `enabled_at` (below), a path's first run starts no earlier than the
  evaluation that starts it, unless its child read false on an earlier one (§3).
- **No reading.** A tick context with neither `LatestTimestamp` nor `LastReadingAt` reads
  `LastReadingAt = tick`, so a tick before the window's first reading reads as zero
  staleness and `signal_loss` cannot fire on an outage that began before the window.
  Replay does not read a rule's `enabled_at` (§3), and the backend does not send it: it is the
  rule's current value, not a history, so a window before the rule was last enabled would
  measure from an instant that did not hold then. So replay and live differ for a tenant that
  has never had a reading: live opens a `signal_loss` rule one timeout after it was enabled,
  and replay never fires it.
- **Active alerts.** One map for the whole call replaces each tick context's
  `ActiveAlerts`, and a tick's `ActiveAlertsUnknown` is not read. A rule enters it as `ActiveAlertSnapshot("firing", instant)` when an
  excursion opens and leaves it when the excursion closes, by hysteresis or auto-resolve, so a
  parent's change is visible to rules later in the order at the same instant. It is delivered at
  that instant when its opening is `fired`, unless the host names the rule in
  `undelivered_rule_ids`: the backend names each rule whose opening goes to no channel outside the
  app, by the channels it has now. An opening that is `suppressed_by_dnd` or `superseded` is never
  delivered in a replay, which reports no later send. The open set of
  §6.5.6 follows the same openings and closes, with the relation read from each rule's
  `supersedes` and its `severity`. An excursion whose opening was `suppressed_by_dnd` is muted
  until it closes, since replay reports neither a re-notification nor the end of Do Not Disturb (§7)
  that would send it.
- **Each evaluation** is §7 steps 1 to 6, so a clear margin (§3) is read open or closed from the
  replayed tracker, as live reads it from the stored one. A rule whose body cannot be evaluated (§1.4), or whose
  `condition_params` is not a payload, is **skipped**: no leaf log, no tracker call. Its
  `alert_state` children never see it fire. The leaf log force-evaluates every leaf alone at the
  root path and records each leaf's first observation and every flip, unknown included
  (`at_ms`, unix ms, and `value`, with `unknown` beside it). The node log records every node in the
  same way, from the evaluation of the root. So a `sustained` turns true at the evaluation that
  found its time complete, never between two evaluations.
- **Events** are the tracker's transitions: `opened` is `superseded` when it was silent (§6.5.6),
  else `suppressed_by_dnd` when the host named the rule for the latest tick, else `fired`; each opening carries its evaluation's `met_by` (§3) when it has one; `hysteresis_started`; `hysteresis_resumed`; a close by
  hysteresis is `closed`; a close by auto-resolve is `auto_resolved`. `continues` and `none` are
  no event.
- **Output**: the evaluation order; events by instant then evaluation order; the leaf log per
  rule in evaluation order; on request, the node log per rule in the same order; and, on request, every evaluation instant with each rule evaluated
  there: its `met` (with `unknown` beside it when unknown) and `firing`, whether an excursion is
  open after it, or `skipped` on a tick. The backend's API keeps each opening, `closed` and
  `auto_resolved`, so it reports one opening and at most one close per excursion, and gives each
  opening the instant of its close. It sends the node log (`TruthsByRule`), not the leaf log, so no
  reader works out a container's truth itself.

**Host side** (`AlertReplayService`; out of the driver's scope):

- Window resolution, the canonical reading stream, the ticks above and their enrichment as of
  each tick. Glucose is the newest reading evaluated by the tick, and `LastReadingAt` is that
  reading's time, so a gap after a reading reads as stale. A newest reading with no value is
  replayed as live reads it (§4): no value, `SensorState` `no_value` from the first such reading
  after the last one with a value, and `LastReadingAt` that last reading's time, found among the
  readings replay has loaded rather than 24 hours back. The sensor state a device status reports
  is read as of each tick through the same enrichment as live, from sensor state reports stored by
  the tick (receipt-gated), so replay sees a report where live could first have read it. Unlike
  live, a report that arrives between readings is evaluated at the next tick, not at its write. `LatestReceivedAt` is its arrival
  when that was a live arrival, else absent (Ticks). `until` is the window's end.
- Do Not Disturb: for each tick, the rules an excursion opening on it, or on a step before the
  next tick, is recorded for as suppressed (the gate live delivery applies on open,
  receipt-gated to the tick).
- Fact timelines, and mapping the driver's output to the API's events and node log.
- The rules a caller excludes are left out of the rule set, as a rule that is off is live: such a rule
  never fires, silences none (§6.5.6), and an `alert_state` leaf over it reads that no alert is open.
- A dry-run rule (the editor's unsaved rule) carries its own `OnUnknown` and
  `glucose_freshness_minutes`; without one it takes the stored rule's when it names one, else
  `hold` and the 12-minute default, so it replays as the live engine evaluates.
  Its scope class, which the Do Not Disturb gate reads, is that of the condition it carries.
- An excursion closes at the first step after the evaluation that found the condition false
  (§6.1).

**What replay cannot know.** Replay does not simulate these, and its result does not show them:

- **Acknowledgement and snooze.** They are user actions that replay does not read. A replayed
  excursion is never acknowledged, so an `alert_state` leaf over `acknowledged` never holds, and
  no snooze or smart-snooze extension quiets it.
- **Repeats** (§6.5.7). Replay reads no rule's `renotify` and reports no re-notification: an
  unanswered replayed excursion would repeat on every interval, which tells nothing a fire does not,
  and a repeat is delivery, not a change in what the rule found.
- **Delivery.** Channels, retries, escalation and info auto-ack: replay reports that an excursion
  opened, not who was told or how. It knows no channel's state then, so a rule whose channels did not
  work silences others in a replay (§6.5.6) and counts as `delivered` to `alert_state`.
- **Manual and rule-disabled closes** (§6.2). The only force-close replay makes is auto-resolve.
- **Scheduled Do Not Disturb.** A schedule keeps no history, so only Do Not Disturb windows
  suppress, as received by the tick.
- **What live saw of imported history.** Such readings were never evaluated as they came, so
  replay evaluates each at its timestamp, aged from it (Ticks).
- **Old data uploaded again into a connection that was already sending.** A reading dated after
  its connection's first arrival is a live arrival however late it was stored. So old readings
  uploaded again into an existing connection, years later, are replayed at that upload. For the day they are
  dated, replay shows no reading where they belong, so the day reads as a gap: its readings read
  stale and `signal_loss` fires through it, and every one of them is evaluated together at the
  upload instant. The same history uploaded for the first time through a new connection (a
  different app or a new connector) is imported history.
- **An outage that ended in a new connection's first upload.** The backlog that upload carries is
  dated before the connection's first arrival, so it is replayed as imported history, and the
  signal loss live raised over the outage is not shown (Ticks).
- **When another fact moved.** Facts other than glucose are read as of each tick, so a write
  between two ticks is seen at the next tick, at most 5 minutes later, where live evaluates the
  rules that read it at the write (§5.2) and its sweep within 30 s.
- **The rules as they were.** Replay evaluates the rules as they are now, not as they were
  stored over the window, and reads no `enabled_at` (above).
- **Clock anomalies** (§5.4) are not reported.
- **What met a hysteresis or a close.** Only an opening's event carries `met_by` (§3). The forecast
  curves and the determination are read at each tick through the same enrichment as live, so replay
  evaluates the same selections.

**Where replay differs from live.** Replay steps the ideal host of §5.3. The backend differs in
these, each by at most its 30 s sweep where the point does not say otherwise:

- **The sweep's phase.** Replay closes a hysteresis window exactly at its end, and sees a change
  with the clock exactly where it falls; the backend's sweep lands up to 30 s later. So a
  condition true again within 30 s after a window's end is a new excursion in replay and a resume
  live, where the sweep has not closed the window yet. Replay hides an opening the backend makes
  in two ways, both from the sweep's phase:
  1. The not-true lease of a wall-clock rule (§3). Live evaluates the rule at every sweep and
     replay only at its changes, so `sustained` records its not-true instants at other moments
     and a run starts up to the cadence apart. A `sustained` body or auto-resolve can then
     complete before the reading goes stale in one and after it in the other.
  2. An `alert_state` child's `for_minutes`. Where replay opens the parent again (one of its
     extra openings), the parent's `triggered_at` moves and the child's escalation clock starts
     over, so the escalation opens later in replay, or not at all.

  Over generated cases, replay hides of the order of one opening
  in a hundred cases, and shows an order of magnitude more extra ones (`live_replay_pairs`).
- **A parent's change seen by its `alert_state` children.** Replay evaluates parents first and
  steps a child at the instant its parent opens or closes (Active alerts). The backend evaluates a
  batch of rules in stored order against one snapshot of the open alerts taken before the batch,
  so a child sees its parent's change at the next sweep, up to 30 s later for each link of a
  chain.
- **A `for_minutes` as long as a longest run.** Replay evaluates a `state_span_active` leaf at the
  instant its `for_minutes` is met, with the facts of the last tick. With 24 hours, or a time that ends
  before the next tick, an open exercise or connection problem is still active there, so replay shows an
  opening that the backend, which reads the span again, never makes (§3).
- **The server's own forecast.** At a tick it reads the readings dated by the tick, among them any
  stored after it, and ages one stored after the tick from its own time. So where a source delivers
  late, replay can forecast from a reading live did not have yet (with two CGMs, one of the primary
  that hides the reading the context holds), or have no forecast for some
  minutes where live had one, and through an outage that a catch-up filled later it shows
  forecasts live did not make.
- **A reading's trend.** Replay derives it from the readings before the reading by timestamp,
  among them any stored after the reading's arrival; live derives it from those stored by then.
  This moves `rate_of_change` and `trend` only where uploads interleave out of order.
- **The backend's separate auto-resolve pass.** The sweep also evaluates the auto-resolve tree of
  every open excursion every 30 s, against a context without glucose facts. Replay evaluates the
  tree only inside an evaluation of its rule (§7 step 5), so a tree over a calendar gate alone,
  on a rule that is not wall-clock, resolves at the rule's next evaluation.

---

## 9. Out of scope for the crate (stays host-side)

- Context enrichment (`SensorContextEnricher` / Prelude's local assembler)
- Persistence of sustained state (`alert_condition_timers`, `alert_condition_not_true`), tracker state, excursions, instances
- Delivery channels, DND dispatch suppression, info auto-ack, per-person mutes and who
  acknowledged
- Sweep scheduling (30 s cadence) — including the wall-clock evaluation of §5.1 and the hysteresis expiry of §6.1
- Around the lapse decision of §6.5.4, which is the crate's: finding the lapsed snoozes, fetching
  the readings for the trend gate, and assembling the snooze conditions' context (§6.5.4). `evaluate_node` flags an unknown value, and the host sends the result as
  `unknown`, which ends the snooze.
- Gating a lapse's, a release's or a repeat's re-notification (§6.5.5, §6.5.6, §6.5.7): Do Not
  Disturb, the rule disabled or unreadable, and the payload; for a repeat also a mute of every channel
  at its level, checked before the write.
- Around repeats (§6.5.7), which are the crate's: reading the clock and the count from the rows,
  running the `repeat` action each sweep, recording a due repeat as owed work, and delivering by level
  (`from_level`, the payload's `level` and `cause`).
- Around silence (§6.5.6), which is the crate's: reading the stored relation and the open set,
  ordering a batch, running the `supersession` action when the open set may have changed, and
  keeping a silent alert from every delivery surface.
- Rule CRUD, host-specific validation (channels, tracker and alert references, `supersedes`:
  the tenant's own rules, not the rule itself, no cycle, and each channel's `from_level` at most the
  highest level of the rule's steps), `RuleReferenceResolver.FilterEvaluable`, topo-sort inputs; the
  condition-tree check and the `renotify` check are the crate's `validate` (§1.4, §6.5.7)

## 10. Known anomalies index

| # | Behaviour | Where | Status |
|---|---|---|---|
| 1 | *(retired: a container without its children cannot be evaluated, so none is a leaf)* | §2.1 | resolved |
| 2 | *(retired: a `type` is exactly its wire string, so no path segment has another casing)* | §2.3 | resolved |
| 3 | *(retired: an unknown child kind cannot be evaluated, so no `not` inverts one)* | §1.4 | resolved |
| 4 | *(retired: `signal_loss` is an ordinary leaf evaluated on the wall clock)* | §5 | resolved |
| 5 | *(retired: hysteresis expires against a persisted `HysteresisStartedAt`, in the tracker and the sweep)* | §6.1 | resolved |
| 6 | *(retired: elapsed time is compared exactly against whole minutes, §1.3; schema 1 mixed `double` arithmetic and casts to decimal, §1.5)* | §1.3 | resolved |
| 7 | *(retired: `loop_enaction_stale` is unknown only by its null enacted timestamp; the `HasEverApsCycled` guard it had changed no result, since the enacted timestamp has no look-back)* | §3 | resolved |
| 8 | `time_since_last_*` treats a missing anchor as +∞ (fires on cold start, unknown only when the host could not read it), deliberately opposite to `loop_stale`, which is unknown without its anchor | §3 | normative |
| 9 | *(retired: a `type` that is not exactly a wire string, such as a member name or ordinal, names no kind and cannot be evaluated)* | §1.2 | resolved |
| 10 | *(retired: a missing input made its leaf false, so `not` over it was true and an open excursion closed when its fact went away; a missing input is now unknown, §2.4, and an unknown root holds, §6.4)* | §3 | resolved |
