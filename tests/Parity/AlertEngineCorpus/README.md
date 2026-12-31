# Alert Engine Golden Corpus

Machine-checkable form of [docs/alerts/engine-semantics.md](../../../docs/alerts/engine-semantics.md):
the normative behaviour of the leaf/node alert evaluation engine, the shared Rust crate
(`nocturne-alerts-core`) consumed by both the backend and Prelude (Android).

Each scenario is a pair of files:

- `<name>.json` — the scenario: alert rules (condition trees as stored in
  `alert_rules.condition_params`) plus a sequence of evaluation ticks, each with an
  explicit `now` and a fully-specified sensor context.
- `<name>.expected.json` — the snapshot: per tick, per rule — root condition truth,
  per-leaf force-eval truths (replay leaf-log semantics), excursion tracker transition
  and state, auto-resolve outcome, and sustained-timer set/clear operations with their
  `(rule, path)` keys.

A tick may carry `supersession`, the host's relation and open set as the evaluate envelope takes
them (engine-semantics.md §6.5.6), which every rule's evaluation on that tick reads. A result
carries `silent: true` only for an opening it silenced, and its tracker `silenced_since` only
while it is set, so a snapshot without them is unchanged.

`replay/` holds the replay driver's scenarios (engine-semantics.md §8) in the same pair form:
`<name>.json` is a rule set plus the ticks to replay it over, each with its context and the
rules Do Not Disturb suppresses a fire for; `<name>.expected.json` is the evaluation order, the
fire/clear/auto-resolve events, the leaf log, and every rule's state on every tick. A replay rule's
`supersedes` is the relation its silent openings (`superseded` events) are read from.

`lifecycle/` holds the open excursion's acknowledgement and snooze (engine-semantics.md §6.5).
`<name>.json` is one rule's tracker driven by the tracker entry points and `evaluate` in order: each
step names its `call` (`tracker_process`, `tracker_force_close`, `tracker_close_elapsed_hysteresis`,
`tracker_act` or `evaluate`) and carries that call's request without `schema_version` and `tracker`,
which the consumer threads from the previous response. An `evaluate` step also goes without `timers`
and `not_true`, threaded from the `evaluate` step before it, and its `rule.id` is the tracker's.
`<name>.expected.json` is, per step, the transition (the `result` for an `evaluate` step),
`malformed_policy` when the response carries it, and the tracker's `state` and lifecycle fields
(`acknowledged_at`, `snoozed_until`, `snooze_count`, `silenced_since`, `watched_until`) after it. The
tracker's `through_doubt` (§6.6) is threaded and not in the snapshot, since what it does is. A host sends
`client_configuration` as stored text where a step has an object; the engine reads both the same.
A scenario that reads a supersession names the tracker's `rule_id` on every step. A step may
carry `renotify`, the rule's repeat policy (engine-semantics.md §6.5.7), which `tracker_process`
reads to start the clock and `tracker_act` reads for a `repeat`, a lapse and a release. The
tracker's `renotify_count` and `renotify_from`, and a renotify transition's `count` and `level`,
appear only when not zero or unset, so a snapshot without a policy is unchanged.

**The corpus is frozen.** The snapshots were generated from the C# engine the crate
replaced, and a committed `.expected.json` is never regenerated: a change in behaviour fails
the parity suites until this corpus and `docs/alerts/engine-semantics.md` change with it,
deliberately.

To add a scenario, write `<name>.json` by hand (in `replay/` for a replay scenario, in
`lifecycle/` for a lifecycle one), then have the engine write its snapshot and review that file
like code:

```bash
cd crates
NOCTURNE_CORPUS_BLESS=1 cargo test -p nocturne-alerts-core --test parity --test replay_parity --test lifecycle_parity
```

Only a scenario with no `.expected.json` is written; without `NOCTURNE_CORPUS_BLESS=1` a
missing snapshot fails the suite.

A result's `next_change_at` (engine-semantics.md §5.3) is pinned only by a snapshot that
carries it. Snapshots written before the engine reported it omit it, and every consumer
compares it only where the snapshot has it; the `next-change-*` scenarios pin it.

Consumers:

1. `crates/nocturne-alerts-core` Rust tests (`tests/parity.rs`, `tests/replay_parity.rs`,
   `tests/lifecycle_parity.rs`),
2. the C ABI's lifecycle round trip (`crates/nocturne-alerts-ffi`, `src/tracker_tests.rs`),
3. the .NET FFI parity suite (`tests/Unit/Nocturne.Alerts.Native.Tests`), whose
   `LifecycleCorpusParityTests` drive `lifecycle/` through the typed tracker bindings,
4. the backend's engine-seam corpus tests (`tests/Unit/Nocturne.API.Tests`, `Services/Alerts/Engines`),
5. Prelude's Kotlin instrumented corpus test (via UniFFI bindings), which does not yet read
   `lifecycle/`: Prelude adds that consumer in its own repository,
6. the Swift package test (`crates/nocturne-alerts-ffi/swift`), which replays `sustained-basic-window`
   and every `lifecycle/` scenario through the UniFFI Swift bindings.

After the backend cuts over to the Rust engine, the snapshots become the single
normative spec, regenerated only by the Rust engine.
