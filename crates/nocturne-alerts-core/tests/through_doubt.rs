//! An answer through a temporary basal that comes and goes
//! (engine-semantics.md §6.6), against a plain reading of its rules over the
//! whole history.

#![allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "test code"
)]

use chrono::{DateTime, TimeDelta, Utc};
use proptest::collection::vec;
use proptest::prelude::*;
use proptest::sample::select;
use serde_json::{Value, json};
use uuid::Uuid;

use nocturne_alerts_core::context::SensorContext;
use nocturne_alerts_core::engine::{EngineState, Rule, WireRule, evaluate_rule};
use nocturne_alerts_core::lifecycle::{ActOutcome, Action, SnoozePolicy};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Basal {
    Over,
    Doubt,
    Ended,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Answer {
    None,
    Acknowledge,
    Snooze(u32),
}

/// A reading `after` minutes past the last one, then what the person does.
#[derive(Debug, Clone, Copy)]
struct Tick {
    after: i64,
    mgdl: i64,
    basal: Basal,
    answer: Answer,
    /// Whether the answer comes before the host closes an elapsed window.
    before_the_close: bool,
}

fn tick() -> impl Strategy<Value = Tick> {
    (
        prop_oneof![8 => Just(5i64), 1 => Just(30), 1 => Just(31)],
        prop_oneof![8 => 48i64..66, 1 => 66i64..74],
        select(vec![Basal::Over, Basal::Doubt, Basal::Doubt, Basal::Ended]),
        prop_oneof![
            4 => Just(Answer::None),
            2 => Just(Answer::Acknowledge),
            1 => (3u32..40).prop_map(Answer::Snooze),
        ],
        any::<bool>(),
    )
        .prop_map(|(after, mgdl, basal, answer, before_the_close)| Tick {
            after,
            mgdl,
            basal,
            answer,
            before_the_close,
        })
}

fn rule() -> Rule {
    let wire: WireRule = serde_json::from_value(json!({
        "id": Uuid::nil(),
        "condition_type": "composite",
        "condition_params": { "schema_version": 2, "operator": "and", "conditions": [
            { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
            { "type": "not", "not": { "child": {
                "type": "temp_basal",
                "temp_basal": { "metric": "rate", "operator": ">", "value": 1 },
            } } },
        ] },
        "temp_basal_unknown": "not_met",
    }))
    .unwrap();
    Rule::try_from(wire).unwrap()
}

fn context(tick: Tick, now: DateTime<Utc>) -> SensorContext {
    let mut context: Value =
        json!({ "latest_value": tick.mgdl, "latest_timestamp": now, "last_reading_at": now });
    match tick.basal {
        Basal::Over => {
            context["active_temp_basal"] =
                json!({ "rate": 2, "scheduled_rate": 1, "started_at": now });
        }
        Basal::Doubt => context["active_temp_basal_unknown"] = json!(true),
        Basal::Ended => {}
    }
    serde_json::from_value(context).unwrap()
}

/// What the person last answered and what has happened since, from the rules
/// alone.
#[derive(Debug, Clone, Copy)]
struct Answered {
    mgdl: i64,
    acknowledged: bool,
    snoozed_until: Option<DateTime<Utc>>,
    /// A gap or the end of the low, after which it can outlast no close.
    broken: bool,
    /// Worse glucose that has not been told yet.
    worse: bool,
}

fn worse(from: i64, to: i64) -> bool {
    from - to >= 10 || (to < 54 && (from >= 54 || from - to >= 5))
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(4000))]

    #[test]
    fn an_opening_is_quiet_exactly_when_the_answer_still_holds(ticks in vec(tick(), 2..24)) {
        let rule = rule();
        let mut state = EngineState::new();
        let mut now: DateTime<Utc> = "2026-01-05T12:00:00Z".parse().unwrap();
        let mut answered: Option<Answered> = None;
        for tick in ticks {
            now += TimeDelta::minutes(tick.after);
            let was_open = state.tracker.excursion_open(rule.id);
            let outcome = evaluate_rule(&rule, &context(tick, now), now, &mut state, false);
            let result = outcome.to_json();
            let low = tick.mgdl < 70;
            let sounds = low && tick.basal != Basal::Over;
            let opened = result["transition"] == "opened";
            let resent = result.get("renotify").is_some();
            prop_assert_eq!(opened, sounds && !was_open);

            let holds = answered.is_some_and(|a| {
                low && !a.broken && !a.worse && tick.after <= 30
                    && !worse(a.mgdl, tick.mgdl)
                    && (was_open || a.acknowledged || a.snoozed_until.is_some_and(|u| u > now))
            });
            if opened {
                let quiet = result.get("answer_kept").is_some();
                prop_assert_eq!(quiet, holds && tick.basal == Basal::Doubt);
                if !quiet {
                    answered = None;
                }
            } else if was_open && sounds {
                if answered.is_some_and(|a| a.worse || worse(a.mgdl, tick.mgdl)) {
                    prop_assert!(resent, "a fall is told: {result}");
                    answered = None;
                } else if let Some(a) = &mut answered {
                    a.broken |= tick.after > 30;
                    // The gap check of §6.5.8.
                    if result.get("acknowledgement_ended").is_some() {
                        prop_assert!(tick.after > 30);
                        a.acknowledged = false;
                    }
                    if resent {
                        answered = None;
                    }
                }
            } else if !was_open && !holds {
                answered = None;
            } else if let Some(a) = &mut answered {
                a.broken |= !low || tick.after > 30;
                a.worse |= low && worse(a.mgdl, tick.mgdl);
            }

            if !tick.before_the_close {
                let _ = state.tracker.close_elapsed_hysteresis(rule.id, now);
            }
            if !state.tracker.excursion_open(rule.id) {
                continue;
            }
            let action = match tick.answer {
                Answer::None => {
                    let _ = state.tracker.close_elapsed_hysteresis(rule.id, now);
                    continue;
                }
                Answer::Acknowledge => Action::Acknowledge,
                Answer::Snooze(minutes) => Action::Snooze {
                    minutes,
                    policy: SnoozePolicy { max_count: 1000, ..SnoozePolicy::default() },
                },
            };
            let before = answered;
            let _ = state.tracker.act(rule.id, &action, None, now);
            let lifecycle = state.tracker.state(rule.id).unwrap().lifecycle;
            let again = action == Action::Acknowledge && before.is_some_and(|a| a.acknowledged);
            if !again {
                answered = Some(Answered {
                    mgdl: tick.mgdl,
                    acknowledged: lifecycle.acknowledged_at.is_some(),
                    snoozed_until: lifecycle.snoozed_until,
                    broken: !low || before.is_some_and(|a| a.broken),
                    worse: false,
                });
            }
            let _ = state.tracker.close_elapsed_hysteresis(rule.id, now);
        }
    }

    /// Whatever the host does between: it leaves windows open, some passes have
    /// no usable reading, and an answer can reach it late.
    #[test]
    fn no_answer_stands_over_a_low_that_ended_or_got_worse(
        ticks in vec((tick(), any::<bool>(), prop::bool::weighted(0.2), prop_oneof![Just(0i64), 1i64..12]), 2..24)
    ) {
        let rule = rule();
        let mut state = EngineState::new();
        let mut now: DateTime<Utc> = "2026-01-05T12:00:00Z".parse().unwrap();
        let mut readings: Vec<(DateTime<Utc>, i64)> = Vec::new();
        let mut answered_at = now;
        for (tick, closes, without_reading, late) in ticks {
            now += TimeDelta::minutes(tick.after);
            let mut wire = context(tick, now);
            if without_reading {
                wire.latest_value = None;
            } else {
                readings.push((now, tick.mgdl));
            }
            let was_open = state.tracker.excursion_open(rule.id);
            let result = evaluate_rule(&rule, &wire, now, &mut state, false).to_json();
            let is_answered = state
                .tracker
                .state(rule.id)
                .is_some_and(|s| s.lifecycle.is_answered());
            if !without_reading && result["root"] == true && is_answered {
                let seen = readings.iter().rfind(|(at, mgdl)| *at <= answered_at && *mgdl < 70);
                prop_assert!(seen.is_some(), "an answer to nothing seen: {result}");
                let &(seen_at, seen) = seen.unwrap();
                prop_assert!(!worse(seen, tick.mgdl), "{result}");
                let has_ended = readings.iter().any(|(at, mgdl)| *at > seen_at && *mgdl >= 70);
                prop_assert!(was_open || !has_ended, "a new low is quiet: {result}");
            }
            if closes {
                let _ = state.tracker.close_elapsed_hysteresis(rule.id, now);
            }
            let action = match tick.answer {
                Answer::None => continue,
                Answer::Acknowledge => Action::Acknowledge,
                Answer::Snooze(minutes) => Action::Snooze {
                    minutes,
                    policy: SnoozePolicy { max_count: 1000, ..SnoozePolicy::default() },
                },
            };
            let given_at = now - TimeDelta::minutes(late);
            if matches!(
                state.tracker.act(rule.id, &action, None, given_at),
                ActOutcome::Acknowledged | ActOutcome::Snoozed
            ) {
                answered_at = given_at;
            }
        }
    }
}
