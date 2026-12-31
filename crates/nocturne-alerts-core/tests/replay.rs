//! The replay driver (engine-semantics.md §8).

#![allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "test code"
)]

use std::collections::{BTreeMap, HashSet};

use chrono::{DateTime, TimeDelta, TimeZone, Utc};
use rust_decimal::Decimal;
use serde_json::{Value, json};
use uuid::Uuid;

use nocturne_alerts_core::context::{PredictedPoint, SensorContext, StartedSpan};
use nocturne_alerts_core::engine::{OnUnknown, Rule};
use nocturne_alerts_core::enums::ForecastCurve;
use nocturne_alerts_core::eval::DEFAULT_GLUCOSE_FRESHNESS;
use nocturne_alerts_core::model::{CURRENT_SCHEMA, ConditionKind, SCHEMA_VERSION};
use nocturne_alerts_core::next_change::RESOLUTION;
use nocturne_alerts_core::replay::{
    ReplayError, ReplayEventKind, ReplayOptions, ReplayRuleState, ReplayTick, replay,
};
use nocturne_alerts_core::truth::Truth;

fn t(minutes: i64) -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 1, 5, 12, 0, 0).unwrap() + TimeDelta::minutes(minutes)
}

fn id(n: u128) -> Uuid {
    Uuid::from_u128(n)
}

/// `doc` as a stored tree's root, naming schema 2 (engine-semantics.md §1.2).
fn rooted(mut doc: Value) -> Value {
    doc[SCHEMA_VERSION] = json!(CURRENT_SCHEMA);
    doc
}

fn rule(n: u128, kind: ConditionKind, params: Value) -> Rule {
    Rule {
        id: id(n),
        condition_type: kind,
        condition_params: rooted(params),
        auto_resolve_enabled: false,
        auto_resolve_params: None,
        on_unknown: OnUnknown::Hold,
        glucose_freshness: DEFAULT_GLUCOSE_FRESHNESS,
        enabled_at: None,
        supersedes: Vec::new(),
        severity: None,
        renotify: None,
        temp_basal_unknown: None,
    }
}

fn below(value: i32) -> Value {
    json!({ "operator": "<", "value": value })
}

fn firing_of(parent: u128) -> Value {
    json!({ "alert_id": id(parent).to_string(), "state": "firing" })
}

fn reading(minutes: i64, mgdl: i64) -> ReplayTick {
    ReplayTick {
        at: t(minutes),
        context: SensorContext {
            latest_value: Some(Decimal::from(mgdl)),
            latest_timestamp: Some(t(minutes)),
            last_reading_at: Some(t(minutes)),
            ..Default::default()
        },
        suppressed_rule_ids: HashSet::new(),
        reading: true,
    }
}

/// The facts as of `minutes`, with no reading since `reading_at`.
fn sample(minutes: i64, reading_at: i64, mgdl: i64) -> ReplayTick {
    ReplayTick {
        reading: false,
        at: t(minutes),
        ..reading(reading_at, mgdl)
    }
}

fn with_ticks() -> ReplayOptions {
    ReplayOptions {
        include_ticks: true,
        ..ReplayOptions::default()
    }
}

fn until(minutes: i64) -> ReplayOptions {
    ReplayOptions {
        include_ticks: true,
        until: Some(t(minutes)),
        ..ReplayOptions::default()
    }
}

fn kinds(
    events: &[nocturne_alerts_core::replay::ReplayEvent],
) -> Vec<(i64, Uuid, ReplayEventKind)> {
    events
        .iter()
        .map(|e| ((e.at - t(0)).num_minutes(), e.rule_id, e.kind))
        .collect()
}

fn instants(events: &[nocturne_alerts_core::replay::ReplayEvent]) -> Vec<TimeDelta> {
    events.iter().map(|e| e.at - t(0)).collect()
}

#[test]
fn a_child_listed_first_runs_after_its_parent_and_sees_its_fire_on_the_same_tick() {
    let rules = [
        rule(2, ConditionKind::AlertState, firing_of(1)),
        rule(1, ConditionKind::Threshold, below(70)),
    ];
    let out = replay(&rules, [reading(0, 60)], with_ticks()).unwrap();

    assert_eq!(out.order, vec![id(1), id(2)]);
    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(1), ReplayEventKind::Fired),
            (0, id(2), ReplayEventKind::Fired)
        ]
    );
}

#[test]
fn a_chain_of_rules_of_any_length_runs_parents_first() {
    const LENGTH: u128 = 5_000;
    let mut rules: Vec<Rule> = (2..=LENGTH)
        .rev()
        .map(|n| rule(n, ConditionKind::AlertState, firing_of(n - 1)))
        .collect();
    rules.push(rule(1, ConditionKind::Threshold, below(70)));

    let ordered_on_a_small_stack = std::thread::Builder::new()
        .stack_size(256 * 1024)
        .spawn(move || {
            replay(&rules, [reading(0, 60)], ReplayOptions::default())
                .unwrap()
                .order
        })
        .unwrap();

    let parents_first: Vec<Uuid> = (1..=LENGTH).map(id).collect();
    assert_eq!(ordered_on_a_small_stack.join().unwrap(), parents_first);
}

#[test]
fn a_cycle_keeps_the_given_order() {
    let rules = [
        rule(1, ConditionKind::AlertState, firing_of(2)),
        rule(2, ConditionKind::AlertState, firing_of(1)),
        rule(3, ConditionKind::Threshold, below(70)),
    ];
    let out = replay(&rules, [reading(0, 60)], ReplayOptions::default()).unwrap();
    assert_eq!(out.order, vec![id(1), id(2), id(3)]);
}

/// With the reading stale, a rule over the target range waits for the next
/// reading at a boundary, as every other glucose rule does in an outage.
#[test]
fn the_range_moving_in_an_outage_evaluates_nothing() {
    let below_target = json!({ "operator": "<", "value_from": { "fact": "target_low" } });
    let evaluated = |boundary: i64| {
        let ranged = |mut tick: ReplayTick, low: i64| {
            tick.context.target_low = Some(Decimal::from(low));
            tick.context.target_range_holds_until = Some(t(if low == 70 { boundary } else { 900 }));
            tick
        };
        let ticks = [
            ranged(reading(0, 75), 70),
            ranged(sample(boundary, 0, 75), 80),
        ];
        let rules = [rule(1, ConditionKind::Threshold, below_target.clone())];
        replay(&rules, ticks, with_ticks())
            .unwrap()
            .ticks
            .unwrap()
            .len()
    };
    assert_eq!(evaluated(12), 2, "a reading exactly the bound old is fresh");
    assert_eq!(evaluated(13), 1);
}

/// An opening says which curve and point met it; the close after it says nothing.
#[test]
fn an_opening_carries_what_met_it_and_a_close_does_not() {
    let forecast = |minutes: i64, mgdl: i64| {
        let mut tick = reading(minutes, 120);
        tick.context.prediction_curves = BTreeMap::from([(
            ForecastCurve::Cob,
            vec![PredictedPoint {
                offset_minutes: 25,
                mgdl: Decimal::from(mgdl),
            }],
        )]);
        tick
    };
    let rules = [rule(
        1,
        ConditionKind::Predicted,
        json!({ "operator": "<", "value": 70, "within_minutes": 30, "curve": "cob" }),
    )];
    let ticks = [
        forecast(0, 90),
        forecast(5, 62),
        forecast(10, 90),
        forecast(15, 90),
    ];
    let out = replay(&rules, ticks, ReplayOptions::default()).unwrap();

    let events = out.to_json()["events"].clone();
    assert_eq!(events[0]["kind"], "fired");
    assert_eq!(
        events[0]["met_by"],
        json!([{ "leaf_id": 0, "kind": "predicted", "curve": "cob", "offset_minutes": 25, "value": 62 }])
    );
    let later = events.as_array().unwrap().iter().skip(1);
    assert!(later.clone().any(|e| e["kind"] == "closed"));
    for event in later {
        assert_eq!(event.get("met_by"), None, "{event}");
    }
}

#[test]
fn a_duplicate_rule_id_is_an_error() {
    let rules = [
        rule(1, ConditionKind::Threshold, below(70)),
        rule(1, ConditionKind::Threshold, below(80)),
    ];
    let err = replay(&rules, [reading(0, 60)], ReplayOptions::default()).unwrap_err();
    assert_eq!(err, ReplayError::DuplicateRuleId(id(1)));
}

/// The .NET host reads the rule out of this wording (`RustAlertEngineException.ReplayStepLimitRule`).
#[test]
fn the_step_limit_error_starts_with_its_rule() {
    let err = ReplayError::StepLimit {
        rule_id: id(7),
        at: t(0),
    };
    assert!(
        err.to_string()
            .starts_with(&format!("rule {} changes more than ", id(7))),
        "{err}"
    );
}

#[test]
fn a_continuous_fire_is_one_excursion_and_a_false_child_restarts_the_sustained_run() {
    let sustained = json!({
        "minutes": 10,
        "child": { "type": "threshold", "threshold": below(70) }
    });
    let rules = [rule(1, ConditionKind::Sustained, sustained)];
    let ticks = [
        reading(0, 60),  // run starts
        reading(5, 60),  // 5 of 10
        reading(10, 60), // held: opens
        reading(15, 60), // continues
        reading(20, 90), // hysteresis, closed by the sweep at once
        reading(25, 60), // run starts again: not a fire
        reading(30, 60),
        reading(35, 60), // held again: opens
    ];
    let out = replay(&rules, ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![
            (10, id(1), ReplayEventKind::Fired),
            (20, id(1), ReplayEventKind::HysteresisStarted),
            (20, id(1), ReplayEventKind::Closed),
            (35, id(1), ReplayEventKind::Fired),
        ]
    );
    assert_eq!(out.events[2].at, t(20) + RESOLUTION);
}

#[test]
fn a_wall_clock_rule_fires_between_readings_where_its_next_change_falls() {
    let rules = [rule(
        1,
        ConditionKind::SignalLoss,
        json!({ "timeout_minutes": 15 }),
    )];
    let out = replay(&rules, [reading(0, 100), reading(40, 100)], until(55)).unwrap();

    assert_eq!(
        instants(&out.events),
        vec![
            TimeDelta::minutes(15),
            TimeDelta::minutes(40),
            TimeDelta::minutes(40) + RESOLUTION,
        ]
    );
    assert_eq!(
        out.events.iter().map(|e| e.kind).collect::<Vec<_>>(),
        vec![
            ReplayEventKind::Fired,
            ReplayEventKind::HysteresisStarted,
            ReplayEventKind::Closed,
        ]
    );
}

#[test]
fn without_until_nothing_is_stepped_after_the_last_tick() {
    let rules = [rule(
        1,
        ConditionKind::SignalLoss,
        json!({ "timeout_minutes": 15 }),
    )];
    let out = replay(&rules, [reading(0, 100)], with_ticks()).unwrap();
    assert!(out.events.is_empty());
}

#[test]
fn a_rule_that_reads_only_glucose_waits_for_the_next_reading_as_live_does() {
    let sustained = json!({
        "minutes": 10,
        "child": { "type": "threshold", "threshold": below(70) }
    });
    let rules = [rule(1, ConditionKind::Sustained, sustained)];
    let ticks = [reading(0, 60), sample(10, 0, 60), reading(15, 60)];
    let out = replay(&rules, ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![(15, id(1), ReplayEventKind::Fired)],
        "live evaluates it per reading, so its run completes on the next one"
    );
    let ticks = out.ticks.unwrap();
    assert_eq!(
        ticks.iter().map(|t| t.at).collect::<Vec<_>>(),
        vec![t(0), t(15)],
        "the sample evaluates nothing"
    );
}

#[test]
fn a_sample_evaluates_a_rule_that_reads_another_fact() {
    let rules = [rule(
        1,
        ConditionKind::Iob,
        json!({ "operator": ">", "value": 3 }),
    )];
    let mut later = sample(10, 0, 100);
    later.context.iob_units = Some(Decimal::from(4));
    let out = replay(&rules, [reading(0, 100), later], with_ticks()).unwrap();
    assert_eq!(
        kinds(&out.events),
        vec![(10, id(1), ReplayEventKind::Fired)]
    );
}

#[test]
fn an_auto_resolve_true_on_the_opening_tick_fires_and_resolves_it_once_until_rearmed() {
    let mut r = rule(1, ConditionKind::Threshold, below(70));
    r.auto_resolve_enabled = true;
    r.auto_resolve_params = Some(rooted(
        json!({ "type": "threshold", "threshold": below(100) }),
    ));
    let ticks = [
        reading(0, 60),
        reading(5, 60),  // still met: awaits re-arm
        reading(10, 80), // body false: re-armed
        reading(15, 60),
    ];
    let out = replay(&[r], ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(1), ReplayEventKind::Fired),
            (0, id(1), ReplayEventKind::AutoResolved),
            (15, id(1), ReplayEventKind::Fired),
            (15, id(1), ReplayEventKind::AutoResolved),
        ]
    );
    let ticks = out.ticks.unwrap();
    assert_eq!(
        ticks[0].rules[0].state,
        Some(ReplayRuleState {
            met: Truth::True,
            firing: false
        })
    );
}

#[test]
fn an_auto_resolved_rule_fires_again_when_its_resolve_tree_goes_false_while_its_body_holds() {
    let mut r = rule(1, ConditionKind::Threshold, below(70));
    r.auto_resolve_enabled = true;
    r.auto_resolve_params = Some(rooted(json!({
        "type": "sustained",
        "sustained": { "minutes": 10, "child": {
            "type": "threshold", "threshold": { "operator": ">", "value": 60 } } },
    })));
    let ticks = [
        reading(0, 65),
        reading(5, 65),
        reading(10, 65), // resolve held 10 minutes: auto-resolved
        reading(15, 65), // resolve still holds: nothing
        reading(20, 45), // resolve false, body true: fires
    ];
    let out = replay(&[r], ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(1), ReplayEventKind::Fired),
            (10, id(1), ReplayEventKind::AutoResolved),
            (20, id(1), ReplayEventKind::Fired),
        ]
    );
}

#[test]
fn an_auto_resolve_that_keeps_holding_keeps_its_timer_and_never_fires_again() {
    let mut r = rule(1, ConditionKind::Threshold, below(70));
    r.auto_resolve_enabled = true;
    r.auto_resolve_params = Some(rooted(json!({
        "type": "sustained",
        "sustained": { "minutes": 10, "child": {
            "type": "threshold", "threshold": { "operator": ">", "value": 60 } } },
    })));
    let ticks = (0..=24).map(|n| reading(n * 5, 65));
    let out = replay(&[r], ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(1), ReplayEventKind::Fired),
            (10, id(1), ReplayEventKind::AutoResolved),
        ]
    );
}

#[test]
fn an_unevaluable_body_is_skipped_on_every_tick() {
    let missing_operator = rule(
        1,
        ConditionKind::Threshold,
        json!({ "operator": null, "value": 70 }),
    );
    let mut unnamed = rule(1, ConditionKind::Threshold, below(70));
    unnamed.condition_params = below(70);
    for r in [missing_operator, unnamed] {
        let out = replay(&[r], [reading(0, 60), reading(5, 60)], with_ticks()).unwrap();

        assert!(out.events.is_empty());
        assert!(out.leaf_transitions.is_empty());
        let ticks = out.ticks.unwrap();
        assert!(ticks.iter().all(|t| t.rules[0].state.is_none()));
    }
}

#[test]
fn a_fire_on_a_suppressed_tick_is_recorded_as_suppressed_and_still_fires_its_children() {
    let rules = [
        rule(1, ConditionKind::Threshold, below(70)),
        rule(2, ConditionKind::AlertState, firing_of(1)),
    ];
    let mut tick = reading(0, 60);
    tick.suppressed_rule_ids.insert(id(1));
    let out = replay(&rules, [tick], ReplayOptions::default()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(1), ReplayEventKind::SuppressedByDnd),
            (0, id(2), ReplayEventKind::Fired)
        ]
    );
}

fn unless_delivered(rule_id: u128, parent: u128) -> Rule {
    rule(
        rule_id,
        ConditionKind::Composite,
        json!({ "operator": "and", "conditions": [
            { "type": "threshold", "threshold": below(70) },
            { "type": "not", "not": { "child": { "type": "alert_state", "alert_state":
                { "alert_id": id(parent).to_string(), "state": "delivered" } } } },
        ] }),
    )
}

#[test]
fn an_alert_that_was_muted_or_reaches_nobody_outside_the_app_does_not_hold_back_a_rule_that_waits_for_its_delivery()
 {
    let rules = [
        rule(1, ConditionKind::Threshold, below(70)),
        unless_delivered(2, 1),
    ];
    let opened = |suppressed: bool, undelivered: bool| {
        let mut tick = reading(0, 60);
        if suppressed {
            tick.suppressed_rule_ids.insert(id(1));
        }
        let options = ReplayOptions {
            undelivered_rule_ids: undelivered.then(|| id(1)).into_iter().collect(),
            ..ReplayOptions::default()
        };
        let out = replay(&rules, [tick], options).unwrap();
        kinds(&out.events)
            .into_iter()
            .filter(|(_, rule_id, _)| *rule_id == id(2))
            .count()
    };
    assert_eq!(opened(false, false), 0);
    assert_eq!(opened(true, false), 1);
    assert_eq!(opened(false, true), 1);
}

#[test]
fn a_rule_that_waits_for_a_delivery_stays_open_when_its_auto_resolve_reads_the_same_state() {
    let opened = |state: &str| {
        let backup = Rule {
            auto_resolve_enabled: true,
            auto_resolve_params: Some(json!({
                "schema_version": 2,
                "type": "alert_state",
                "alert_state": { "alert_id": id(1).to_string(), "state": state },
            })),
            ..unless_delivered(2, 1)
        };
        let rules = [rule(1, ConditionKind::Threshold, below(70)), backup];
        let ticks = [0, 5, 10].map(|minutes| {
            let mut tick = reading(minutes, 60);
            tick.suppressed_rule_ids.insert(id(1));
            tick
        });
        let out = replay(&rules, ticks, ReplayOptions::default()).unwrap();
        kinds(&out.events)
            .into_iter()
            .filter(|(_, rule_id, _)| *rule_id == id(2))
            .map(|(_, _, kind)| kind)
            .collect::<Vec<_>>()
    };
    assert_eq!(opened("delivered"), vec![ReplayEventKind::Fired]);
    assert_eq!(
        opened("firing"),
        vec![ReplayEventKind::Fired, ReplayEventKind::AutoResolved]
    );
}

#[test]
fn an_alert_that_opened_superseded_is_not_delivered() {
    let superseder = Rule {
        supersedes: vec![id(1)],
        ..rule(3, ConditionKind::Threshold, below(65))
    };
    let rules = [
        superseder,
        rule(1, ConditionKind::Threshold, below(70)),
        unless_delivered(2, 1),
    ];
    let out = replay(&rules, [reading(0, 60)], ReplayOptions::default()).unwrap();
    assert_eq!(
        kinds(&out.events),
        vec![
            (0, id(3), ReplayEventKind::Fired),
            (0, id(1), ReplayEventKind::Superseded),
            (0, id(2), ReplayEventKind::Fired),
        ]
    );
}

#[test]
fn a_tick_with_no_reading_reads_as_fresh_and_a_gap_after_one_reads_as_stale() {
    let rules = [rule(
        1,
        ConditionKind::SignalLoss,
        json!({ "timeout_minutes": 15 }),
    )];
    let empty = |minutes| ReplayTick {
        at: t(minutes),
        context: SensorContext::default(),
        suppressed_rule_ids: HashSet::new(),
        reading: false,
    };
    let stale = |minutes| ReplayTick {
        at: t(minutes),
        context: SensorContext {
            latest_value: Some(Decimal::from(100)),
            latest_timestamp: Some(t(20)),
            last_reading_at: Some(t(20)),
            ..Default::default()
        },
        suppressed_rule_ids: HashSet::new(),
        reading: false,
    };
    let ticks = [empty(0), empty(15), reading(20, 100), stale(30), stale(35)];
    let out = replay(&rules, ticks, with_ticks()).unwrap();

    assert_eq!(
        kinds(&out.events),
        vec![(35, id(1), ReplayEventKind::Fired)]
    );
}

#[test]
fn the_leaf_log_records_the_first_observation_and_every_flip() {
    let composite = json!({
        "operator": "and",
        "conditions": [
            { "type": "threshold", "threshold": below(70) },
            { "type": "threshold", "threshold": below(200) }
        ]
    });
    let rules = [rule(1, ConditionKind::Composite, composite)];
    let out = replay(
        &rules,
        [
            reading(0, 100),
            reading(5, 60),
            reading(10, 60),
            reading(15, 100),
        ],
        ReplayOptions::default(),
    )
    .unwrap();

    let json = out.to_json();
    let ms = |m| t(m).timestamp_millis();
    assert_eq!(
        json["leaf_transitions"],
        json!([{
            "rule_id": id(1).to_string(),
            "leaves": [
                { "leaf_id": 0, "points": [
                    { "at_ms": ms(0), "value": false },
                    { "at_ms": ms(5), "value": true },
                    { "at_ms": ms(15), "value": false }
                ]},
                { "leaf_id": 1, "points": [{ "at_ms": ms(0), "value": true }] }
            ]
        }])
    );
}

/// The points of `rule`'s node `node`: minutes, and the truth from then on.
fn node_points(
    rules: &[Rule],
    ticks: Vec<ReplayTick>,
    rule: u128,
    node: usize,
) -> Vec<(i64, Truth)> {
    let options = ReplayOptions {
        include_nodes: true,
        until: Some(t(60)),
        ..ReplayOptions::default()
    };
    let out = replay(rules, ticks, options).unwrap();
    let logs = out.node_transitions.unwrap();
    let log = logs.iter().find(|log| log.rule_id == id(rule)).unwrap();
    log.nodes[node]
        .iter()
        .map(|p| ((p.at - t(0)).num_minutes(), p.value))
        .collect()
}

#[test]
fn the_node_log_holds_containers_and_leaves_in_pre_order() {
    let body = json!({
        "operator": "or",
        "conditions": [
            { "type": "not", "not": { "child": { "type": "threshold", "threshold": below(70) } } },
            { "type": "threshold", "threshold": below(50) }
        ]
    });
    let rules = [rule(1, ConditionKind::Composite, body)];
    let ticks = [reading(0, 100), reading(5, 60)];
    let options = ReplayOptions {
        include_nodes: true,
        ..ReplayOptions::default()
    };

    let ms = |m| t(m).timestamp_millis();
    let flips =
        |from: bool| json!([{ "at_ms": ms(0), "value": from }, { "at_ms": ms(5), "value": !from }]);
    let out = replay(&rules, ticks.clone(), options).unwrap().to_json();
    assert_eq!(
        out["node_transitions"],
        json!([{ "rule_id": id(1).to_string(), "nodes": [
            { "node_id": 0, "points": flips(true) },
            { "node_id": 1, "points": flips(true) },
            { "node_id": 2, "points": flips(false) },
            { "node_id": 3, "points": [{ "at_ms": ms(0), "value": false }] }
        ]}])
    );

    let without = replay(&rules, ticks, ReplayOptions::default())
        .unwrap()
        .to_json();
    assert!(without.get("node_transitions").is_none());
    assert_eq!(without["leaf_transitions"], out["leaf_transitions"]);
}

/// Below 70 from minute 0, with no reading from minute 5 to 40: nothing
/// evaluates the rule at minute 15.
#[test]
fn a_sustained_node_turns_true_at_an_evaluation_and_not_in_a_gap() {
    let low = json!({ "minutes": 15, "child": { "type": "threshold", "threshold": below(70) } });
    let rules = [rule(1, ConditionKind::Sustained, low)];
    let gap = |back| {
        vec![
            reading(0, 65),
            reading(5, 65),
            sample(20, 5, 65),
            reading(40, back),
        ]
    };

    assert_eq!(node_points(&rules, gap(80), 1, 0), vec![(0, Truth::False)]);
    assert_eq!(
        node_points(&rules, gap(65), 1, 0),
        vec![(0, Truth::False), (40, Truth::True)]
    );
}

#[test]
fn a_not_of_an_unknown_fact_is_unknown_in_the_node_log() {
    let body = json!({ "child": { "type": "iob", "iob": { "operator": ">=", "value": 1 } } });
    let rules = [rule(1, ConditionKind::Not, body)];

    assert_eq!(
        node_points(&rules, vec![reading(0, 100)], 1, 0),
        vec![(0, Truth::Unknown)]
    );
}

/// The other alert opens at minute 25, so "not firing" has broken its run.
#[test]
fn a_sustained_not_of_another_alert_starts_over_when_that_alert_opens() {
    let quiet = json!({ "minutes": 15, "child": { "type": "not", "not": { "child": {
        "type": "alert_state", "alert_state": firing_of(1)
    } } } });
    let rules = [
        rule(1, ConditionKind::Threshold, below(70)),
        rule(2, ConditionKind::Sustained, quiet),
    ];
    let ticks = (0..=6).map(|i| reading(i * 5, if i < 5 { 100 } else { 60 }));

    assert_eq!(
        node_points(&rules, ticks.collect(), 2, 0),
        vec![(0, Truth::False), (15, Truth::True), (25, Truth::False)]
    );
}

/// Engine-semantics.md §8: a rule's `enabled_at` is the rule's current value,
/// so a window before it is replayed as if the host had not sent it.
#[test]
fn enabled_at_changes_nothing_in_a_replay() {
    let mut override_since_eleven = reading(0, 100);
    override_since_eleven.context.active_override = Some(StartedSpan { started_at: t(-60) });
    let ticks: Vec<ReplayTick> = (0..=8)
        .map(|i| ReplayTick {
            at: t(i * 5),
            ..override_since_eleven.clone()
        })
        .collect();
    let sustained = rule(
        1,
        ConditionKind::Sustained,
        json!({ "minutes": 30, "child": {
            "type": "override_active", "override_active": { "is_active": true }
        } }),
    );
    let never_read: Vec<ReplayTick> = ticks
        .iter()
        .map(|tick| ReplayTick {
            context: SensorContext::default(),
            ..tick.clone()
        })
        .collect();
    let signal_loss = rule(
        2,
        ConditionKind::SignalLoss,
        json!({ "timeout_minutes": 30 }),
    );
    let enabled = |r: &Rule| Rule {
        enabled_at: Some(t(-180)),
        ..r.clone()
    };

    let out = replay(&[enabled(&sustained)], ticks.clone(), with_ticks()).unwrap();
    assert_eq!(
        kinds(&out.events),
        vec![(30, id(1), ReplayEventKind::Fired)]
    );
    assert_eq!(out, replay(&[sustained], ticks, with_ticks()).unwrap());

    let out = replay(&[enabled(&signal_loss)], never_read.clone(), with_ticks()).unwrap();
    assert_eq!(kinds(&out.events), vec![]);
    assert_eq!(
        out,
        replay(&[signal_loss], never_read, with_ticks()).unwrap()
    );
}

/// The replay knows which of its own alerts are open, whatever the host could
/// read.
#[test]
fn a_tick_whose_alerts_were_not_read_still_reads_the_replay_s_own() {
    let rules = [
        rule(1, ConditionKind::Threshold, below(70)),
        rule(
            2,
            ConditionKind::Not,
            json!({ "child": { "type": "alert_state", "alert_state": firing_of(1) } }),
        ),
    ];
    let unread = |minutes, mgdl| {
        let mut tick = reading(minutes, mgdl);
        tick.context.active_alerts_unknown = true;
        tick
    };
    let out = replay(&rules, [unread(0, 100), unread(5, 60)], with_ticks()).unwrap();
    let child: Vec<Truth> = out
        .ticks
        .unwrap()
        .iter()
        .flat_map(|tick| &tick.rules)
        .filter(|r| r.rule_id == id(2))
        .map(|r| r.state.unwrap().met)
        .collect();
    assert_eq!(child, vec![Truth::True, Truth::False]);
}

/// A fact other than glucose moves between readings: the sample opens the rule.
#[test]
fn a_sample_evaluates_a_rule_that_reads_glucose_and_another_fact() {
    let both = json!({ "operator": "and", "conditions": [
        { "type": "threshold", "threshold": below(70) },
        { "type": "iob", "iob": { "operator": ">", "value": 2 } },
    ] });
    let with_iob = |mut tick: ReplayTick, units: i64| {
        tick.context.iob_units = Some(Decimal::from(units));
        tick
    };
    let ticks = [with_iob(reading(0, 60), 1), with_iob(sample(3, 0, 60), 3)];
    let out = replay(
        &[rule(1, ConditionKind::Composite, both)],
        ticks,
        with_ticks(),
    )
    .unwrap();
    assert_eq!(kinds(&out.events), vec![(3, id(1), ReplayEventKind::Fired)]);
}

/// A parent that auto-resolved is not firing, so a child that waits for it to
/// fire a while stays quiet.
#[test]
fn an_auto_resolved_parent_is_no_longer_firing_for_its_child() {
    let parent = Rule {
        auto_resolve_enabled: true,
        auto_resolve_params: Some(rooted(json!({
            "type": "threshold", "threshold": { "operator": ">", "value": 60 }
        }))),
        ..rule(1, ConditionKind::Threshold, below(70))
    };
    let mut fifteen_minutes = firing_of(1);
    fifteen_minutes["for_minutes"] = json!(15);
    let child = rule(2, ConditionKind::AlertState, fifteen_minutes);
    let ticks = [0, 5, 10, 15, 20, 25].map(|m| reading(m, if m == 0 { 55 } else { 65 }));
    let out = replay(&[parent, child], ticks, with_ticks()).unwrap();
    assert!(
        out.events.iter().all(|e| e.rule_id == id(1)),
        "{:?}",
        out.events
    );
}

/// The outage never ends: the open excursion goes through hysteresis where
/// the hold reaches its bound, whether or not samples fall in between.
#[test]
fn a_hold_closes_its_excursion_at_the_bound_between_ticks() {
    let day = 24 * 60;
    let held_from = 5;
    let without_reading = |minutes| {
        let mut tick = sample(minutes, 0, 60);
        tick.context = SensorContext::default();
        tick.context.last_reading_at = Some(t(0));
        tick
    };
    let sampled: Vec<ReplayTick> = (1..=30)
        .map(|n| without_reading(held_from + 60 * n))
        .collect();
    for samples in [Vec::new(), sampled] {
        let mut first = without_reading(held_from);
        first.reading = true;
        let ticks = [reading(0, 60), first].into_iter().chain(samples);
        let rules = [rule(1, ConditionKind::Threshold, below(70))];
        let out = replay(&rules, ticks, until(held_from + 32 * 60)).unwrap();
        assert_eq!(
            kinds(&out.events),
            vec![
                (0, id(1), ReplayEventKind::Fired),
                (held_from + day, id(1), ReplayEventKind::HysteresisStarted),
                (held_from + day, id(1), ReplayEventKind::Closed),
            ]
        );
    }
}

/// The step limit is one of each stretch between ticks, not of the replay.
#[test]
fn a_long_replay_that_steps_between_every_reading_completes() {
    let stale = |minutes: i64| json!({ "type": "staleness", "staleness": { "operator": ">=", "minutes": minutes } });
    let body = json!({ "operator": "or", "conditions": [stale(2), stale(4)] });
    let ticks = (0..12 * 48).map(|n| reading(5 * n, 100));
    let out = replay(
        &[rule(1, ConditionKind::Composite, body)],
        ticks,
        ReplayOptions::default(),
    );
    assert!(out.is_ok(), "{:?}", out.err());
}
