//! A long gap ends an acknowledgement (engine-semantics.md §6.5.8), over
//! random runs of readings, outages and acknowledgements, against the rule
//! stated on the readings alone.

#![allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::arithmetic_side_effects,
    reason = "test code"
)]

use chrono::{DateTime, TimeDelta, TimeZone, Utc};
use proptest::prelude::*;
use serde_json::json;
use uuid::Uuid;

use nocturne_alerts_core::clock_anomaly::ClockAnchor;
use nocturne_alerts_core::context::SensorContext;
use nocturne_alerts_core::engine::{EngineState, Evaluation, Rule, WireRule, evaluate_rule};
use nocturne_alerts_core::excursion::TransitionType;
use nocturne_alerts_core::lifecycle::{ActOutcome, Action, RenotifyCause};
use nocturne_alerts_core::long_gap::{Arrival, LONG_GAP};

const RULE_ID: Uuid = Uuid::from_u128(1);

fn low_rule() -> Rule {
    let wire: WireRule = serde_json::from_value(json!({
        "id": RULE_ID,
        "condition_type": "threshold",
        "condition_params": { "schema_version": 2, "operator": "<", "value": 70 },
    }))
    .unwrap();
    Rule::try_from(wire).unwrap()
}

#[derive(Debug, Clone, Copy)]
enum Event {
    /// A reading taken and judged at the event, low or not.
    Reading {
        low: bool,
    },
    /// An evaluation of the newest reading, however old.
    Tick,
    Acknowledge,
}

fn events() -> impl Strategy<Value = Vec<(i64, Event)>> {
    let event = prop_oneof![
        6 => Just(Event::Reading { low: true }),
        1 => Just(Event::Reading { low: false }),
        2 => Just(Event::Tick),
        2 => Just(Event::Acknowledge),
    ];
    let minutes = prop_oneof![6 => 1i64..12, 2 => 12i64..45, 1 => 45i64..400];
    prop::collection::vec((minutes, event), 1..60)
}

struct Run {
    rule: Rule,
    state: EngineState,
    reading: Option<(DateTime<Utc>, bool)>,
}

impl Run {
    fn evaluate(&mut self, now: DateTime<Utc>) -> Evaluation {
        let ctx: SensorContext = self.reading.map_or_else(
            || serde_json::from_value(json!({})).unwrap(),
            |(at, low)| {
                serde_json::from_value(json!({
                    "latest_value": if low { 60 } else { 100 },
                    "latest_timestamp": at,
                    "last_reading_at": at,
                }))
                .unwrap()
            },
        );
        evaluate_rule(&self.rule, &ctx, now, &mut self.state, false)
            .evaluation
            .unwrap()
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(2_000))]

    /// An acknowledgement ends exactly at the first low reading of a still
    /// open excursion after more than the bound without a reading, counted
    /// from the later of the last reading and the acknowledgement, and the
    /// alert is sent then and at no other time but an opening.
    #[test]
    fn an_acknowledgement_ends_exactly_after_a_long_gap(events in events()) {
        let mut run = Run { rule: low_rule(), state: EngineState::new(), reading: None };
        let mut now = Utc.with_ymd_and_hms(2026, 1, 5, 12, 0, 0).unwrap();
        // The model: the acknowledgement, the last reading judged since it, and
        // whether a gap was seen by a reading that was not low.
        let mut acknowledged: Option<DateTime<Utc>> = None;
        let mut judged: Option<DateTime<Utc>> = None;
        let mut open_gap = false;
        for (minutes, event) in events {
            now += TimeDelta::minutes(minutes);
            match event {
                Event::Acknowledge => {
                    let was_open = run.state.tracker.excursion_open(RULE_ID);
                    let _ = run.state.tracker.act(RULE_ID, &Action::Acknowledge, None, now);
                    if was_open && acknowledged.is_none() {
                        acknowledged = Some(now);
                        judged = None;
                        open_gap = false;
                    }
                }
                Event::Tick => {
                    let e = run.evaluate(now);
                    prop_assert!(!e.acknowledgement_ended);
                    prop_assert!(e.renotify.is_none());
                    if e.transition.kind == TransitionType::ExcursionClosed {
                        acknowledged = None;
                    }
                }
                Event::Reading { low } => {
                    run.reading = Some((now, low));
                    let gap = acknowledged.is_some_and(|ack| {
                        now - ack > LONG_GAP && (open_gap || now - judged.unwrap_or(ack) > LONG_GAP)
                    });
                    let e = run.evaluate(now);
                    let open = run.state.tracker.excursion_open(RULE_ID);
                    prop_assert_eq!(e.acknowledgement_ended, gap && low);
                    prop_assert_eq!(
                        e.renotify.map(|r| r.cause),
                        (gap && low).then_some(RenotifyCause::Gap)
                    );
                    if !open || (gap && low) {
                        acknowledged = None;
                    } else if gap {
                        open_gap = true;
                    } else {
                        judged = Some(now);
                        open_gap = false;
                    }
                }
            }
            let lifecycle = run.state.tracker.state(RULE_ID).map(|s| s.lifecycle).unwrap_or_default();
            prop_assert_eq!(lifecycle.acknowledged_at, acknowledged);
            prop_assert!(lifecycle.watched_until.is_none() || acknowledged.is_some());
        }
    }
}

fn start() -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 1, 5, 12, 0, 0).unwrap()
}

fn at(minutes: i64) -> DateTime<Utc> {
    start() + TimeDelta::minutes(minutes)
}

fn rule_of(condition: serde_json::Value, renotify: serde_json::Value) -> Rule {
    let mut wire = json!({ "id": RULE_ID, "renotify": renotify });
    wire.as_object_mut()
        .unwrap()
        .extend(condition.as_object().unwrap().clone());
    Rule::try_from(serde_json::from_value::<WireRule>(wire).unwrap()).unwrap()
}

fn evaluate(
    rule: &Rule,
    state: &mut EngineState,
    now: DateTime<Utc>,
    ctx: serde_json::Value,
) -> Evaluation {
    evaluate_rule(
        rule,
        &serde_json::from_value(ctx).unwrap(),
        now,
        state,
        false,
    )
    .evaluation
    .unwrap()
}

/// `rule` opened at noon on `met` and acknowledged a minute later.
fn acknowledged(rule: &Rule, met: serde_json::Value) -> EngineState {
    let mut state = EngineState::new();
    let opened = evaluate(rule, &mut state, start(), met);
    assert_eq!(opened.transition.kind, TransitionType::ExcursionOpened);
    let _ = state
        .tracker
        .act(RULE_ID, &Action::Acknowledge, rule.renotify.as_ref(), at(1));
    state
}

fn reading(minutes: i64, mgdl: Option<i64>) -> serde_json::Value {
    json!({ "latest_value": mgdl, "latest_timestamp": at(minutes), "last_reading_at": at(minutes) })
}

/// Below 70, or no pump insulin left: the second half holds the rule true on
/// its own, whatever becomes of the glucose.
fn low_or_empty_reservoir() -> Rule {
    rule_of(
        json!({
            "condition_type": "composite",
            "condition_params": { "schema_version": 2, "operator": "or", "conditions": [
                { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
                { "type": "reservoir", "reservoir": { "operator": "<", "value": 5 } },
            ] },
        }),
        json!(null),
    )
}

/// Readings nobody could be warned by (no value, a sensor that is not ok, or
/// stale) do not bridge a gap, though the rule's other half stays true on
/// every evaluation.
#[test]
fn an_unusable_reading_fills_no_gap() {
    let rule = low_or_empty_reservoir();
    let with = |mut ctx: serde_json::Value, extra: serde_json::Value| {
        ctx["reservoir_units"] = json!(1);
        for (key, value) in extra.as_object().unwrap() {
            ctx[key] = value.clone();
        }
        ctx
    };
    let none = json!({});
    let cases = [
        ("no value", with(reading(20, None), none.clone())),
        (
            "sensor not ok",
            with(
                reading(20, Some(60)),
                json!({ "sensor_state": { "state": "warmup" } }),
            ),
        ),
        ("stale", with(reading(5, Some(60)), none.clone())),
    ];
    for (label, unusable) in cases {
        let mut state = acknowledged(&rule, with(reading(0, Some(60)), none.clone()));
        let _ = evaluate(
            &rule,
            &mut state,
            at(2),
            with(reading(2, Some(60)), none.clone()),
        );
        assert!(!evaluate(&rule, &mut state, at(20), unusable).acknowledgement_ended);
        let back = evaluate(
            &rule,
            &mut state,
            at(40),
            with(reading(40, Some(60)), none.clone()),
        );
        assert!(back.acknowledgement_ended, "{label}");
    }

    let mut state = acknowledged(&rule, with(reading(0, Some(60)), none.clone()));
    for minutes in [2, 20, 40] {
        let usable = evaluate(
            &rule,
            &mut state,
            at(minutes),
            with(reading(minutes, Some(60)), none.clone()),
        );
        assert!(
            !usable.acknowledgement_ended,
            "a usable reading at {minutes}"
        );
    }
}

/// A stored end of watch beyond the clock tolerance ahead is reported on every
/// evaluation of the acknowledged alert: while the acknowledgement is too young
/// to end, on the reading that is no longer low, and on the one that ends it.
#[test]
fn an_end_of_watch_ahead_of_the_clock_is_reported() {
    let rule = low_rule();
    for (minutes, mgdl, ends) in [(5, 60, false), (40, 100, false), (40, 60, true)] {
        let mut state = acknowledged(&rule, reading(0, Some(60)));
        let mut tracker = state.tracker.state(RULE_ID).unwrap().clone();
        tracker.lifecycle.watched_until = Some(at(minutes + 30));
        state.tracker.restore_state(RULE_ID, tracker);

        let e = evaluate(&rule, &mut state, at(minutes), reading(minutes, Some(mgdl)));

        assert_eq!(e.acknowledgement_ended, ends);
        assert!(
            e.clock_anomaly
                .iter()
                .any(|a| a == (ClockAnchor::WatchedUntil, TimeDelta::minutes(30))),
            "{minutes} minutes in, at {mgdl}"
        );
    }
}

/// A forecast is judged on the readings it is made from, so a rule over nothing
/// else measures the gap between those.
#[test]
fn a_gap_of_a_forecast_rule_runs_between_readings() {
    let rule = rule_of(
        json!({ "condition_type": "predicted",
            "condition_params": { "schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30 } }),
        json!(null),
    );
    let falling = |minutes| {
        let mut ctx = reading(minutes, Some(100));
        ctx["predictions"] = json!([{ "offset_minutes": 20, "mgdl": 60 }]);
        ctx
    };
    for (next, ends) in [(32, false), (33, true)] {
        let mut state = acknowledged(&rule, falling(0));
        let _ = evaluate(&rule, &mut state, at(2), falling(2));
        let e = evaluate(&rule, &mut state, at(next), falling(next));
        assert_eq!(e.acknowledgement_ended, ends, "next reading at {next}");
    }
}

/// A reading from before the watch began says nothing about the stretch after
/// it, so it neither lengthens the gap nor fills it.
#[test]
fn an_arrival_from_before_the_watch_changes_no_gap() {
    let rule = low_rule();
    let arrival = |minutes| Arrival {
        at: at(minutes),
        received_at: at(minutes),
    };
    for (next, ends) in [(32, false), (33, true)] {
        let mut state = acknowledged(&rule, reading(0, Some(60)));
        let _ = evaluate(&rule, &mut state, at(2), reading(2, Some(60)));
        state.arrivals = vec![arrival(-60)];
        let e = evaluate(&rule, &mut state, at(next), reading(next, Some(60)));
        assert_eq!(e.acknowledgement_ended, ends, "next reading at {next}");
    }
}

/// A rule over the loop's determination measures the gap between
/// determinations by their own times, beside a fact that has none.
#[test]
fn a_gap_between_determinations_runs_from_the_time_of_the_last_one() {
    let rule = rule_of(
        json!({
            "condition_type": "composite",
            "condition_params": { "schema_version": 2, "operator": "and", "conditions": [
                { "type": "eventual_glucose", "eventual_glucose": { "operator": "<", "value": 70 } },
                { "type": "iob", "iob": { "operator": ">", "value": 1 } },
            ] },
        }),
        json!(null),
    );
    let made = |minutes| json!({ "iob_units": 2, "aps_determination": { "at": at(minutes), "eventual_mgdl": 50 } });
    for (next, ends) in [(40, false), (41, true)] {
        let mut state = acknowledged(&rule, made(0));
        // Judged at 12:15 on the determination of 12:10.
        let _ = evaluate(&rule, &mut state, at(15), made(10));
        let e = evaluate(&rule, &mut state, at(next), made(next));
        assert_eq!(
            e.acknowledgement_ended, ends,
            "next determination at {next}"
        );
    }
}

/// The repeat clock of an alert sent again after a gap starts then, whether
/// or not the excursion had one: the policy may be newer than the alert.
#[test]
fn a_gap_starts_the_repeat_clock_of_a_rule_that_repeats() {
    let low = json!({
        "condition_type": "threshold",
        "condition_params": { "schema_version": 2, "operator": "<", "value": 70 },
    });
    let quiet = rule_of(low.clone(), json!(null));
    let repeats = rule_of(low, json!({ "interval_minutes": 15 }));
    for (opened_by, judged_by, clock) in [
        (&quiet, &quiet, None),
        (&quiet, &repeats, Some(at(60))),
        (&repeats, &repeats, Some(at(60))),
    ] {
        let mut state = acknowledged(opened_by, reading(0, Some(60)));
        let e = evaluate(judged_by, &mut state, at(60), reading(60, Some(60)));
        assert!(e.acknowledgement_ended);
        let lifecycle = state.tracker.state(RULE_ID).unwrap().lifecycle;
        assert_eq!(lifecycle.renotify_from, clock);
    }
}

/// An excursion of a rule that repeats has its clock from the opening.
#[test]
fn an_opening_starts_the_repeat_clock() {
    let rule = rule_of(
        json!({
            "condition_type": "threshold",
            "condition_params": { "schema_version": 2, "operator": "<", "value": 70 },
        }),
        json!({ "interval_minutes": 15 }),
    );
    let mut state = EngineState::new();
    let _ = evaluate(&rule, &mut state, start(), reading(0, Some(60)));
    let _ = evaluate(&rule, &mut state, at(5), reading(5, Some(60)));
    let policy = rule.renotify.as_ref().unwrap();
    assert_eq!(state.tracker.repeat_due_at(RULE_ID, policy), Some(at(15)));
    let repeat = |state: &mut EngineState, now| {
        state
            .tracker
            .act(RULE_ID, &Action::Repeat, Some(policy), now)
    };
    assert_eq!(repeat(&mut state, at(14)), ActOutcome::None);
    assert!(matches!(repeat(&mut state, at(15)), ActOutcome::Renotify(r) if r.count == 1));
}

/// How late a reading came is measured to its arrival, not to the evaluation.
#[test]
fn a_reading_that_came_in_time_counts_however_late_it_is_judged() {
    let rule = low_or_empty_reservoir();
    let received = |taken: i64, after: i64| {
        let mut ctx = reading(taken, Some(60));
        ctx["reservoir_units"] = json!(1);
        ctx["latest_received_at"] = json!(at(taken + after));
        ctx
    };
    let mut state = acknowledged(&rule, received(-25, 25));
    let _ = evaluate(&rule, &mut state, at(6), received(-25, 25));
    let back = evaluate(&rule, &mut state, at(32), received(25, 5));
    assert!(
        back.acknowledgement_ended,
        "the gap runs from the reading 25 minutes before noon"
    );
}
