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

use nocturne_alerts_core::context::SensorContext;
use nocturne_alerts_core::engine::{EngineState, Evaluation, Rule, WireRule, evaluate_rule};
use nocturne_alerts_core::excursion::TransitionType;
use nocturne_alerts_core::lifecycle::{Action, RenotifyCause};
use nocturne_alerts_core::long_gap::LONG_GAP;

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
