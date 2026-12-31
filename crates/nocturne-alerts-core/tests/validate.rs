//! Reading condition trees: every shape that cannot be evaluated as written is
//! rejected (engine-semantics.md §1.4), and validation reports all of them.

#![allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "test code"
)]

use chrono::{DateTime, TimeZone, Utc};
use serde_json::{Value, json};
use uuid::Uuid;

use nocturne_alerts_core::context::SensorContext;
use nocturne_alerts_core::engine::{EngineState, OnUnknown, Rule, evaluate_rule};
use nocturne_alerts_core::eval::DEFAULT_GLUCOSE_FRESHNESS;
use nocturne_alerts_core::model::{
    CURRENT_SCHEMA, ConditionKind, Node, ParseError, Reason, SCHEMA_VERSION, parse_payload,
};
use nocturne_alerts_core::paths::{AUTO_RESOLVE_ROOT, SNOOZE_ROOT};
use nocturne_alerts_core::validate::{snooze_tree, validate_node, validate_rule};

fn now() -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 1, 5, 12, 0, 0).unwrap()
}

fn low() -> Value {
    json!({ "type": "threshold", "threshold": { "operator": "<", "value": 70 } })
}

/// `doc` as a stored tree's root, naming schema 2 (engine-semantics.md §1.2).
fn rooted(doc: Value) -> Value {
    named(doc, Some(json!(CURRENT_SCHEMA)))
}

/// `doc` with its root's `schema_version` set to `schema`, or removed.
fn named(mut doc: Value, schema: Option<Value>) -> Value {
    if let Value::Object(fields) = &mut doc {
        fields.shift_remove(SCHEMA_VERSION);
        if let Some(schema) = schema {
            fields.insert(SCHEMA_VERSION.to_owned(), schema);
        }
    }
    doc
}

/// [`Node::parse`] of `v` stored as a root.
fn parse(v: &Value) -> Result<Node, Vec<ParseError>> {
    Node::parse(&rooted(v.clone())).map_err(|e| e.0)
}

/// [`validate_rule`] of `params` stored as a rule body.
fn validate_body(condition_type: &str, params: &Value) -> Vec<ParseError> {
    validate_rule(condition_type, &rooted(params.clone()))
}

/// [`validate_node`] of `node` stored as a root.
fn validate_tree(node: &Value, root: &str) -> Vec<ParseError> {
    validate_node(&rooted(node.clone()), root)
}

fn composite(operator: &str, conditions: Value) -> Value {
    json!({ "type": "composite", "composite": { "operator": operator, "conditions": conditions } })
}

/// Every problem reading `v` as a node.
fn parse_issues(v: &Value) -> Vec<ParseError> {
    parse(v).expect_err("tree cannot be evaluated")
}

fn issue(path: &str, reason: Reason) -> ParseError {
    ParseError::new(path, reason)
}

fn leaf(kind: &str, payload: Value) -> Value {
    json!({ "type": kind, kind: payload })
}

fn issues_of(kind: &str, payload: Value) -> Vec<ParseError> {
    validate_body(
        "composite",
        &json!({ "operator": "and", "conditions": [leaf(kind, payload)] }),
    )
}

fn at_leaf(kind: &str, reasons: &[Reason]) -> Vec<ParseError> {
    reasons
        .iter()
        .map(|&r| issue(&format!("composite[0].{kind}"), r))
        .collect()
}

// ---------------------------------------------------------------------------
// Shapes that cannot be evaluated
// ---------------------------------------------------------------------------

#[test]
fn a_composite_needs_conditions() {
    for (conditions, path) in [
        (json!({ "operator": "or" }), "composite[0].composite"),
        (
            json!({ "operator": "or", "conditions": [] }),
            "composite[0].composite",
        ),
        (
            json!({ "operator": "or", "conditions": null }),
            "composite[0].composite",
        ),
    ] {
        let tree = composite(
            "and",
            json!([{ "type": "composite", "composite": conditions }]),
        );
        assert_eq!(
            parse_issues(&tree),
            vec![issue(path, Reason::ListEmpty("conditions"))],
            "{tree}"
        );
    }
}

#[test]
fn a_composite_needs_a_known_operator() {
    let missing = json!({ "type": "composite", "composite": { "conditions": [low()] } });
    assert_eq!(
        parse_issues(&missing),
        vec![issue("composite", Reason::FieldMissing("operator"))]
    );
    assert_eq!(
        parse_issues(&composite("AND", json!([low()]))),
        vec![issue("composite", Reason::UnknownValue("operator"))]
    );
}

#[test]
fn a_null_composite_slot_cannot_be_evaluated() {
    assert_eq!(
        parse_issues(&composite("and", json!([low(), null]))),
        vec![issue("composite[1].", Reason::ConditionMissing)]
    );
}

#[test]
fn not_and_sustained_need_a_child() {
    assert_eq!(
        parse_issues(&json!({ "type": "not", "not": {} })),
        vec![issue("not", Reason::FieldMissing("child"))]
    );
    assert_eq!(
        parse_issues(&json!({ "type": "sustained", "sustained": { "minutes": 5 } })),
        vec![issue("sustained", Reason::FieldMissing("child"))]
    );
}

#[test]
fn a_node_needs_its_payload() {
    for kind in [
        "composite",
        "not",
        "sustained",
        "threshold",
        "pump_suspended",
    ] {
        assert_eq!(
            parse_issues(&composite("and", json!([{ "type": kind }]))),
            vec![issue(
                &format!("composite[0].{kind}"),
                Reason::PayloadMissing
            )],
            "{kind}"
        );
    }
    assert_eq!(
        parse_payload(ConditionKind::Threshold, &Value::Null)
            .unwrap_err()
            .0,
        vec![issue("threshold", Reason::PayloadMissing)]
    );
}

#[test]
fn a_child_without_a_type_cannot_be_evaluated() {
    let not = json!({ "type": "not", "not": { "child": { "threshold": { "operator": "<" } } } });
    assert_eq!(
        parse_issues(&not),
        vec![issue("not[0].", Reason::TypeMissing)]
    );
    let slot = composite("or", json!([{ "type": null }]));
    assert_eq!(
        parse_issues(&slot),
        vec![issue("composite[0].", Reason::TypeMissing)]
    );
    let root = rooted(json!({ "threshold": { "operator": "<", "value": 70 } }));
    assert_eq!(
        Node::parse_rooted(&root, "auto_resolve").unwrap_err().0,
        vec![issue("auto_resolve", Reason::TypeMissing)]
    );
}

#[test]
fn a_type_that_is_not_exactly_a_wire_name_cannot_be_evaluated() {
    for (tree, path) in [
        (json!({ "type": "warp_drive" }), "warp_drive"),
        (
            json!({ "type": "RateOfChange", "rate_of_change": { "operator": "<=", "value": -3 } }),
            "RateOfChange",
        ),
        (
            json!({ "type": "THRESHOLD", "threshold": { "operator": "<", "value": 70 } }),
            "THRESHOLD",
        ),
        (
            json!({ "type": "0", "threshold": { "operator": "<", "value": 70 } }),
            "0",
        ),
        (
            json!({ "type": "not", "not": { "child": { "type": "warp_drive" } } }),
            "not[0].warp_drive",
        ),
        (
            composite(
                "and",
                json!([{ "type": "PumpState", "pump_state": { "mode": "Suspended", "is_active": true } }]),
            ),
            "composite[0].PumpState",
        ),
    ] {
        assert_eq!(
            parse_issues(&tree),
            vec![issue(path, Reason::UnknownKind)],
            "{tree}"
        );
    }
}

#[test]
fn a_node_carries_only_its_own_kinds_payload() {
    let tree = composite(
        "and",
        json!([{ "type": "threshold", "threshold": { "operator": "<", "value": 70 },
                 "iob": { "operator": ">", "value": 1 } }]),
    );
    assert_eq!(
        parse_issues(&tree),
        vec![issue("composite[0].threshold", Reason::UnknownField)]
    );
}

#[test]
fn a_null_property_reads_as_absent() {
    let tree = composite(
        "and",
        json!([{ "type": "threshold", "iob": null,
                 "threshold": { "operator": "<", "value": 70, "note": null } }]),
    );
    assert!(parse(&tree).is_ok());
}

#[test]
fn a_fault_the_evaluation_order_would_never_reach_still_rejects_the_tree() {
    let short_circuited = composite("or", json!([low(), null]));
    assert!(parse(&short_circuited).is_err());
    let behind_zero_minutes = json!({
        "type": "sustained",
        "sustained": { "minutes": 0, "child": { "type": "threshold", "threshold": {} } }
    });
    assert_eq!(
        parse_issues(&behind_zero_minutes),
        vec![
            issue("sustained", Reason::MinutesNotPositive("minutes")),
            issue("sustained[0].threshold", Reason::FieldMissing("operator")),
            issue("sustained[0].threshold", Reason::FieldMissing("value")),
        ]
    );
}

#[test]
fn every_problem_a_save_rejects_fails_evaluation() {
    for tree in [
        json!({ "type": "not", "not": {} }),
        json!({ "type": "sustained", "sustained": { "minutes": 0, "child": low() } }),
        composite("xor", json!([low()])),
        composite("and", json!([])),
        json!({ "type": "threshold", "threshold": { "operator": "sideways", "value": 70 } }),
        json!({ "type": "iob", "iob": { "operator": "=>", "value": 1 } }),
        leaf("signal_loss", json!({ "timeoutMinutes": 20 })),
        leaf("time_of_day", json!({ "from": "09:00", "to": "09:00" })),
        leaf("day_of_week", json!({ "days": [] })),
        leaf(
            "state_span_active",
            json!({ "category": "PumpMode", "is_active": true }),
        ),
        leaf("trend", json!({ "bucket": "sideways" })),
        leaf("staleness", json!({ "operator": ">", "minutes": -1 })),
    ] {
        assert!(parse(&tree).is_err(), "{tree}");
    }
}

// ---------------------------------------------------------------------------
// Driver behaviour
// ---------------------------------------------------------------------------

fn rule(condition_params: Value) -> Rule {
    Rule {
        id: Uuid::from_u128(1),
        condition_type: ConditionKind::Composite,
        condition_params: rooted(condition_params),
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

fn reading(value: i64) -> SensorContext {
    serde_json::from_value(json!({
        "latest_value": value,
        "latest_timestamp": now(),
        "last_reading_at": now(),
    }))
    .unwrap()
}

#[test]
fn a_rule_that_cannot_be_evaluated_is_skipped_with_its_state_untouched() {
    let mut state = EngineState::new();
    let good = rule(json!({ "operator": "and", "conditions": [low()] }));
    let opened = evaluate_rule(&good, &reading(60), now(), &mut state, true);
    assert!(opened.evaluation.is_some_and(|e| e.tracker.is_some()));
    let before = format!("{:?}", state.tracker.state(good.id));

    let bad = rule(json!({ "operator": "and", "conditions": [low(), null] }));
    let outcome = evaluate_rule(&bad, &reading(200), now(), &mut state, true);
    assert!(outcome.evaluation.is_none());
    assert_eq!(format!("{:?}", state.tracker.state(bad.id)), before);
}

#[test]
fn an_auto_resolve_tree_that_cannot_be_evaluated_never_resolves() {
    let mut state = EngineState::new();
    let mut r = rule(json!({ "operator": "and", "conditions": [low()] }));
    r.auto_resolve_enabled = true;
    r.auto_resolve_params = Some(rooted(composite(
        "or",
        json!([
            { "type": "threshold", "threshold": { "operator": ">", "value": 50 } },
            null
        ]),
    )));
    let outcome = evaluate_rule(&r, &reading(60), now(), &mut state, true);
    assert!(outcome.evaluation.is_some_and(|e| !e.auto_resolved));
    assert!(state.tracker.active_excursion_id(r.id).is_some());
}

// ---------------------------------------------------------------------------
// Validation reports every problem
// ---------------------------------------------------------------------------

#[test]
fn a_valid_rule_has_no_issues() {
    let params = json!({ "operator": "and", "conditions": [
        low(),
        { "type": "sustained", "sustained": { "minutes": 15, "child":
            { "type": "rate_of_change", "rate_of_change": { "operator": "<=", "value": -2 } } } },
        { "type": "not", "not": { "child": { "type": "do_not_disturb", "do_not_disturb": { "is_active": true } } } },
        { "type": "time_since_last_carb", "time_since_last_carb": { "operator": ">=", "minutes": 30 } },
        { "type": "alert_state", "alert_state": { "alert_id": "00000000-0000-0000-0000-0000000000aa", "state": "firing" } }
    ]});
    assert_eq!(validate_body("composite", &params), vec![]);
}

#[test]
fn validation_reports_every_problem_in_the_tree() {
    let params = json!({ "operator": "and", "conditions": [
        { "type": "warp_drive" },
        { "type": "Threshold", "threshold": { "operator": "<", "value": 70 } },
        { "type": "threshold", "threshold": { "operator": "sideways", "value": 70 } },
        { "type": "iob", "iob": { "operator": "=>", "value": 1 } },
        { "type": "alert_state", "alert_state": { "alert_id": "00000000-0000-0000-0000-0000000000aa", "state": "Firing" } },
        { "type": "composite", "composite": { "operator": "xor", "conditions": [low()] } },
        { "type": "composite", "composite": { "operator": "or", "conditions": [] } },
        { "type": "not", "not": {} },
        { "type": "sustained", "sustained": { "minutes": 0 } },
        null,
        { "type": "rate_of_change", "rate_of_change": {} },
        { "type": "RateOfChange", "rate_of_change": { "operator": "<=" } }
    ]});
    assert_eq!(
        validate_body("composite", &params),
        vec![
            issue("composite[0].warp_drive", Reason::UnknownKind),
            issue("composite[1].Threshold", Reason::UnknownKind),
            issue("composite[2].threshold", Reason::UnknownValue("operator")),
            issue("composite[3].iob", Reason::UnknownValue("operator")),
            issue("composite[4].alert_state", Reason::UnknownValue("state")),
            issue("composite[5].composite", Reason::UnknownValue("operator")),
            issue("composite[6].composite", Reason::ListEmpty("conditions")),
            issue("composite[7].not", Reason::FieldMissing("child")),
            issue(
                "composite[8].sustained",
                Reason::MinutesNotPositive("minutes")
            ),
            issue("composite[8].sustained", Reason::FieldMissing("child")),
            issue("composite[9].", Reason::ConditionMissing),
            issue(
                "composite[10].rate_of_change",
                Reason::FieldMissing("operator")
            ),
            issue(
                "composite[10].rate_of_change",
                Reason::FieldMissing("value")
            ),
            issue("composite[11].RateOfChange", Reason::UnknownKind),
        ]
    );
}

#[test]
fn validation_rejects_a_root_that_is_not_the_wire_name_or_has_no_payload() {
    assert_eq!(
        validate_body("Threshold", &json!({ "operator": "<", "value": 70 })),
        vec![issue("Threshold", Reason::UnknownKind)]
    );
    assert_eq!(
        validate_body("warp_drive", &json!({})),
        vec![issue("warp_drive", Reason::UnknownKind)]
    );
    assert_eq!(
        validate_body("threshold", &Value::Null),
        vec![issue("threshold", Reason::PayloadMissing)]
    );
    assert_eq!(
        validate_body("threshold", &json!({})),
        vec![
            issue("threshold", Reason::FieldMissing("operator")),
            issue("threshold", Reason::FieldMissing("value"))
        ]
    );
}

#[test]
fn a_value_of_the_wrong_json_kind_is_reported_with_its_path_and_field() {
    let params = json!({ "operator": "and", "conditions": [
        low(),
        { "type": "not", "not": { "child": { "type": "iob", "iob": { "operator": "<", "value": "lots" } } } }
    ]});
    let issues = validate_body("composite", &params);
    assert_eq!(
        issues,
        vec![issue(
            "composite[1].not[0].iob",
            Reason::InvalidField("value")
        )]
    );
    assert_eq!(issues[0].reason.field(), Some("value"));
}

#[test]
fn validating_a_node_roots_paths_at_the_scope() {
    let tree = composite(
        "and",
        json!([{ "type": "trend", "trend": { "bucket": "falling" } }, { "type": "cob", "cob": {} }]),
    );
    assert_eq!(
        validate_tree(&tree, "auto_resolve"),
        vec![
            issue("auto_resolve[1].cob", Reason::FieldMissing("operator")),
            issue("auto_resolve[1].cob", Reason::FieldMissing("value"))
        ]
    );
    assert_eq!(
        validate_tree(&json!([]), "snooze"),
        vec![issue("snooze", Reason::NotAnObject)]
    );
}

#[test]
fn reasons_never_carry_payload_values() {
    let params = json!({ "operator": "and", "conditions": [
        { "type": "threshold", "threshold": { "operator": "sideways-123", "value": 70 } }
    ]});
    let rendered: Vec<String> = validate_body("composite", &params)
        .iter()
        .map(ToString::to_string)
        .collect();
    assert_eq!(
        rendered,
        vec!["unknown_value at 'composite[0].threshold' (field 'operator')"]
    );
}

#[test]
fn validation_rejects_properties_no_node_or_payload_has() {
    assert_eq!(
        validate_body("signal_loss", &json!({ "timeoutMinutes": 20 })),
        vec![
            issue("signal_loss", Reason::UnknownField),
            issue("signal_loss", Reason::FieldMissing("timeout_minutes")),
        ]
    );
    assert_eq!(
        issues_of("threshold", json!({ "operator": "<", "threshold": 70 })),
        at_leaf(
            "threshold",
            &[Reason::UnknownField, Reason::FieldMissing("value")]
        )
    );
    assert_eq!(
        issues_of(
            "pump_suspended",
            json!({ "is_active": true, "forMinutes": 10 })
        ),
        at_leaf("pump_suspended", &[Reason::UnknownField])
    );
    let stray = json!({ "operator": "and", "conditions": [
        { "type": "threshold", "threshold": { "operator": "<", "value": 70 }, "note": "x" }
    ]});
    assert_eq!(
        validate_body("composite", &stray),
        vec![issue("composite[0].threshold", Reason::UnknownField)]
    );
}

#[test]
fn a_property_name_in_another_case_is_not_read() {
    assert_eq!(
        parse_issues(
            &json!({ "Type": "threshold", "threshold": { "operator": "<", "value": 70 } })
        ),
        vec![issue("", Reason::TypeMissing)]
    );
    assert_eq!(
        issues_of("threshold", json!({ "Operator": "<", "VALUE": 70 })),
        at_leaf(
            "threshold",
            &[
                Reason::UnknownField,
                Reason::FieldMissing("operator"),
                Reason::FieldMissing("value")
            ]
        )
    );
}

#[test]
fn validation_rejects_missing_operands() {
    let cases: Vec<(&str, Value, Reason)> = vec![
        (
            "rate_of_change",
            json!({ "operator": "<=" }),
            Reason::FieldMissing("value"),
        ),
        (
            "staleness",
            json!({ "operator": ">=" }),
            Reason::FieldMissing("minutes"),
        ),
        (
            "staleness",
            json!({ "minutes": 15 }),
            Reason::FieldMissing("operator"),
        ),
        (
            "predicted",
            json!({ "operator": "<", "value": 70 }),
            Reason::FieldMissing("within_minutes"),
        ),
        (
            "iob",
            json!({ "operator": ">" }),
            Reason::FieldMissing("value"),
        ),
        (
            "alert_state",
            json!({ "state": "firing" }),
            Reason::FieldMissing("alert_id"),
        ),
        (
            "alert_state",
            json!({ "alert_id": "00000000-0000-0000-0000-0000000000aa" }),
            Reason::FieldMissing("state"),
        ),
        (
            "loop_stale",
            json!({ "operator": ">" }),
            Reason::FieldMissing("minutes"),
        ),
        (
            "override_active",
            json!({}),
            Reason::FieldMissing("is_active"),
        ),
        (
            "sleep_session_active",
            json!({ "is_active": null }),
            Reason::FieldMissing("is_active"),
        ),
        (
            "temp_basal",
            json!({ "operator": ">", "value": 1 }),
            Reason::FieldMissing("metric"),
        ),
        (
            "time_since_last_carb",
            json!({ "minutes": 30 }),
            Reason::FieldMissing("operator"),
        ),
        (
            "pump_state",
            json!({ "is_active": false }),
            Reason::FieldMissing("mode"),
        ),
        (
            "state_span_active",
            json!({ "category": "Override" }),
            Reason::FieldMissing("is_active"),
        ),
        (
            "tracker_age",
            json!({ "operator": ">=", "minutes": 30 }),
            Reason::FieldMissing("tracker_definition_id"),
        ),
        ("trend", json!({}), Reason::FieldMissing("bucket")),
    ];
    for (kind, payload, reason) in cases {
        assert_eq!(issues_of(kind, payload), at_leaf(kind, &[reason]), "{kind}");
    }
}

#[test]
fn validation_rejects_enum_values_no_member_has() {
    let cases: Vec<(&str, Value, Reason)> = vec![
        (
            "trend",
            json!({ "bucket": "sideways" }),
            Reason::UnknownValue("bucket"),
        ),
        (
            "trend",
            json!({ "bucket": "FLAT" }),
            Reason::UnknownValue("bucket"),
        ),
        (
            "temp_basal",
            json!({ "metric": 0, "operator": ">", "value": 1 }),
            Reason::InvalidField("metric"),
        ),
        (
            "time_since_last_bolus",
            json!({ "operator": 1, "minutes": 5 }),
            Reason::InvalidField("operator"),
        ),
        (
            "glucose_bucket",
            json!({ "buckets": ["low", "LOW"] }),
            Reason::UnknownValue("buckets"),
        ),
        (
            "day_of_week",
            json!({ "days": [1] }),
            Reason::InvalidField("days"),
        ),
        (
            "day_of_week",
            json!({ "days": ["Monday"] }),
            Reason::UnknownValue("days"),
        ),
        (
            "pump_state",
            json!({ "mode": "suspended", "is_active": false }),
            Reason::UnknownValue("mode"),
        ),
        (
            "state_span_active",
            json!({ "category": 4, "is_active": true }),
            Reason::InvalidField("category"),
        ),
        (
            "time_of_day",
            json!({ "from": "09:00", "to": "17:00", "timezone": "ETC/GMT-2" }),
            Reason::InvalidField("timezone"),
        ),
        (
            "time_of_day",
            json!({ "from": "09:00", "to": "17:00", "timezone": "AUS Eastern Standard Time" }),
            Reason::InvalidField("timezone"),
        ),
        (
            "time_of_day",
            json!({ "from": "09:00", "to": "17:00", "timezone": "" }),
            Reason::InvalidField("timezone"),
        ),
    ];
    for (kind, payload, reason) in cases {
        assert_eq!(issues_of(kind, payload), at_leaf(kind, &[reason]), "{kind}");
    }
}

#[test]
fn validation_rejects_empty_lists() {
    for (kind, field, payload) in [
        ("glucose_bucket", "buckets", json!({ "buckets": [] })),
        ("glucose_bucket", "buckets", json!({})),
        ("day_of_week", "days", json!({ "days": [] })),
        ("day_of_week", "days", json!({ "days": null })),
    ] {
        assert_eq!(
            issues_of(kind, payload),
            at_leaf(kind, &[Reason::ListEmpty(field)]),
            "{kind}"
        );
    }
}

#[test]
fn validation_rejects_time_windows_that_never_open() {
    assert_eq!(
        issues_of("time_of_day", json!({ "from": "9:00", "to": "17:00" })),
        at_leaf("time_of_day", &[Reason::InvalidTime("from")])
    );
    assert_eq!(
        issues_of("time_of_day", json!({ "from": "+9:30", "to": "17:00" })),
        at_leaf("time_of_day", &[Reason::InvalidTime("from")])
    );
    assert_eq!(
        issues_of("time_of_day", json!({ "from": "09:00", "to": "24:00" })),
        at_leaf("time_of_day", &[Reason::InvalidTime("to")])
    );
    assert_eq!(
        issues_of("time_of_day", json!({ "from": "22:00" })),
        at_leaf("time_of_day", &[Reason::FieldMissing("to")])
    );
    assert_eq!(
        issues_of("time_of_day", json!({ "from": "08:00", "to": "08:00" })),
        at_leaf("time_of_day", &[Reason::EmptyWindow])
    );
    assert_eq!(
        issues_of(
            "time_of_day",
            json!({ "from": "22:00", "to": "06:00", "timezone": null })
        ),
        vec![]
    );
}

#[test]
fn validation_rejects_a_generic_state_span_on_the_pump_mode_category() {
    let pump_mode = json!({ "category": "PumpMode", "is_active": true });
    assert_eq!(
        validate_body("state_span_active", &pump_mode),
        vec![issue("state_span_active", Reason::PumpModeCategory)]
    );
    let nested = json!({ "minutes": 10, "child": { "type": "not", "not": { "child":
        leaf("state_span_active", json!({ "category": "PumpMode", "is_active": false })) } } });
    assert_eq!(
        validate_body("sustained", &nested),
        vec![issue(
            "sustained[0].not[0].state_span_active",
            Reason::PumpModeCategory
        )]
    );
    assert_eq!(Reason::PumpModeCategory.field(), Some("category"));
}

#[test]
fn validation_rejects_durations_that_leave_a_leaf_never_or_always_true() {
    for minutes in [0, -5] {
        assert_eq!(
            issues_of("signal_loss", json!({ "timeout_minutes": minutes })),
            at_leaf(
                "signal_loss",
                &[Reason::MinutesNotPositive("timeout_minutes")]
            ),
            "{minutes}"
        );
        assert_eq!(
            issues_of(
                "predicted",
                json!({ "operator": "<=", "value": 70, "within_minutes": minutes })
            ),
            at_leaf("predicted", &[Reason::MinutesNotPositive("within_minutes")]),
            "{minutes}"
        );
    }
    for (kind, payload, field) in [
        (
            "staleness",
            json!({ "operator": ">", "minutes": -1 }),
            "minutes",
        ),
        (
            "site_age",
            json!({ "operator": ">=", "minutes": -1 }),
            "minutes",
        ),
        (
            "sensor_age",
            json!({ "operator": "<", "minutes": -1440 }),
            "minutes",
        ),
        (
            "loop_stale",
            json!({ "operator": "<", "minutes": -10 }),
            "minutes",
        ),
        (
            "loop_enaction_stale",
            json!({ "operator": ">=", "minutes": -10 }),
            "minutes",
        ),
        (
            "time_since_last_carb",
            json!({ "operator": ">=", "minutes": -1 }),
            "minutes",
        ),
        (
            "time_since_last_bolus",
            json!({ "operator": "<", "minutes": -1 }),
            "minutes",
        ),
    ] {
        assert_eq!(
            issues_of(kind, payload),
            at_leaf(kind, &[Reason::MinutesNegative(field)]),
            "{kind}"
        );
    }
    for (kind, payload) in [
        ("staleness", json!({ "operator": ">", "minutes": 0 })),
        ("site_age", json!({ "operator": ">=", "minutes": 0 })),
        ("sensor_age", json!({ "operator": "<", "minutes": 0 })),
        ("loop_stale", json!({ "operator": ">", "minutes": 0 })),
        (
            "time_since_last_carb",
            json!({ "operator": ">=", "minutes": 0 }),
        ),
        (
            "tracker_age",
            json!({ "tracker_definition_id": "00000000-0000-0000-0000-0000000000bb",
                    "operator": ">=", "minutes": -60 }),
        ),
        (
            "pump_suspended",
            json!({ "is_active": true, "for_minutes": -5 }),
        ),
    ] {
        assert_eq!(issues_of(kind, payload), vec![], "{kind}");
    }
    assert_eq!(
        Reason::MinutesNotPositive("timeout_minutes").field(),
        Some("timeout_minutes")
    );
}

/// The shapes the producers of stored trees write: the rule editor's
/// defaults (`makeDefault` in the web app's `alerts/types.ts`), the demo and
/// tracker-sync seeds, and the alerts-redesign and sleep-conversion
/// migrations. None may be rejected on save.
#[test]
fn every_producer_shape_saves() {
    let tracker = "00000000-0000-0000-0000-0000000000bb";
    let alert = "00000000-0000-0000-0000-0000000000aa";
    let editor = vec![
        leaf("threshold", json!({ "operator": "<", "value": 70 })),
        leaf("rate_of_change", json!({ "operator": "<=", "value": -3 })),
        leaf("staleness", json!({ "operator": ">=", "minutes": 15 })),
        leaf(
            "predicted",
            json!({ "operator": "<=", "value": 70, "within_minutes": 30 }),
        ),
        leaf("trend", json!({ "bucket": "falling" })),
        leaf(
            "time_of_day",
            json!({ "from": "22:00", "to": "06:00", "timezone": "Australia/Sydney" }),
        ),
        leaf("iob", json!({ "operator": ">=", "value": 1 })),
        leaf("cob", json!({ "operator": ">=", "value": 10 })),
        leaf("reservoir", json!({ "operator": "<=", "value": 10 })),
        leaf("site_age", json!({ "operator": ">=", "minutes": 4320 })),
        leaf("sensor_age", json!({ "operator": ">=", "minutes": 14400 })),
        leaf(
            "alert_state",
            json!({ "alert_id": alert, "state": "firing" }),
        ),
        leaf(
            "alert_state",
            json!({ "alert_id": alert, "state": "acknowledged", "for_minutes": null }),
        ),
        leaf("loop_stale", json!({ "operator": ">", "minutes": 15 })),
        leaf(
            "loop_enaction_stale",
            json!({ "operator": ">", "minutes": 15 }),
        ),
        leaf("pump_suspended", json!({ "is_active": true })),
        leaf("pump_battery", json!({ "operator": "<=", "value": 20 })),
        leaf(
            "temp_basal",
            json!({ "metric": "rate", "operator": ">=", "value": 1 }),
        ),
        leaf("uploader_battery", json!({ "operator": "<=", "value": 20 })),
        leaf("override_active", json!({ "is_active": true })),
        leaf(
            "sensitivity_ratio",
            json!({ "operator": "<", "value": 0.8 }),
        ),
        leaf("do_not_disturb", json!({ "is_active": false })),
        leaf("signal_loss", json!({ "timeout_minutes": 30 })),
        leaf("glucose_bucket", json!({ "buckets": ["low"] })),
        leaf(
            "time_since_last_carb",
            json!({ "operator": ">=", "minutes": 30 }),
        ),
        leaf(
            "time_since_last_bolus",
            json!({ "operator": ">=", "minutes": 60 }),
        ),
        leaf("day_of_week", json!({ "days": ["monday"] })),
        leaf(
            "pump_state",
            json!({ "mode": "Suspended", "is_active": true }),
        ),
        leaf(
            "state_span_active",
            json!({ "category": "Override", "is_active": true }),
        ),
        leaf("sleep_session_active", json!({ "is_active": true })),
        leaf(
            "tracker_age",
            json!({ "tracker_definition_id": tracker, "operator": ">=", "minutes": 0 }),
        ),
        leaf("sustained", json!({ "minutes": 15, "child": low() })),
        leaf("not", json!({ "child": low() })),
    ];
    let body = json!({ "operator": "and", "conditions": editor });
    assert_eq!(validate_body("composite", &body), vec![]);

    // Rules the editor saved before it stripped `_uid` from a group's children.
    let with_uids = json!({ "operator": "or", "conditions": [
        { "type": "threshold", "_uid": "4b1c", "threshold": { "operator": "<", "value": 70 } },
        { "type": "not", "_uid": "4b1d", "not": { "child":
            { "type": "trend", "_uid": "4b1e", "trend": { "bucket": "flat" } } } }
    ]});
    assert_eq!(validate_body("composite", &with_uids), vec![]);
    assert_eq!(validate_tree(&leaf("composite", body), "snooze"), vec![]);

    let staleness = leaf("staleness", json!({ "operator": ">", "minutes": 15 }));
    for (kind, payload) in [
        ("threshold", json!({ "operator": "<", "value": 55 })),
        ("signal_loss", json!({ "timeout_minutes": 30 })),
        (
            "tracker_age",
            json!({ "tracker_definition_id": tracker, "operator": ">=", "minutes": 90 }),
        ),
        ("reservoir", json!({ "operator": "<", "value": 20 })),
        ("sleep_session_active", json!({ "is_active": true })),
        ("sustained", json!({ "minutes": 10, "child": staleness })),
    ] {
        assert_eq!(validate_body(kind, &payload), vec![], "{kind}");
    }
}

// ---------------------------------------------------------------------------
// predicted curve selection (§3 `predicted`)
// ---------------------------------------------------------------------------

fn predicted(selectors: Value) -> Value {
    let mut payload = json!({ "operator": "<", "value": 70, "within_minutes": 30 });
    for (k, v) in selectors.as_object().unwrap() {
        payload[k] = v.clone();
    }
    payload
}

#[test]
fn a_predicted_takes_at_most_one_selector() {
    for (selectors, second) in [
        (json!({ "curve": "iob", "min_of": ["cob"] }), "min_of"),
        (json!({ "curve": "iob", "max_of": ["cob"] }), "max_of"),
        (json!({ "min_of": ["iob"], "max_of": ["cob"] }), "max_of"),
        (
            json!({ "curve": "iob", "min_of": ["iob"], "max_of": ["cob"] }),
            "min_of",
        ),
    ] {
        assert_eq!(
            issues_of("predicted", predicted(selectors)),
            at_leaf("predicted", &[Reason::SelectorConflict(second)])
        );
    }
}

#[test]
fn a_selector_names_curves_the_engine_knows_and_lists_at_least_one() {
    assert_eq!(
        issues_of("predicted", predicted(json!({ "curve": "ar2" }))),
        at_leaf("predicted", &[Reason::UnknownValue("curve")])
    );
    assert_eq!(
        issues_of("predicted", predicted(json!({ "curve": "IOB" }))),
        at_leaf("predicted", &[Reason::UnknownValue("curve")])
    );
    assert_eq!(
        issues_of("predicted", predicted(json!({ "min_of": ["iob", "ar2"] }))),
        at_leaf("predicted", &[Reason::UnknownValue("min_of")])
    );
    assert_eq!(
        issues_of("predicted", predicted(json!({ "max_of": [] }))),
        at_leaf("predicted", &[Reason::ListEmpty("max_of")])
    );
    assert_eq!(
        issues_of("predicted", predicted(json!({ "min_of": "iob" }))),
        at_leaf("predicted", &[Reason::InvalidField("min_of")])
    );
}

#[test]
fn every_selector_alone_and_none_read() {
    for selectors in [
        json!({}),
        json!({ "curve": "default" }),
        json!({ "curve": "zt" }),
        json!({ "min_of": ["iob", "cob", "uam", "zt"] }),
        json!({ "max_of": ["default"] }),
        json!({ "curve": null, "min_of": ["uam"], "max_of": null }),
    ] {
        assert_eq!(issues_of("predicted", predicted(selectors)), []);
    }
}

#[test]
fn the_loop_leaves_take_an_operator_a_value_and_a_clear_margin() {
    for kind in ["eventual_glucose", "carbs_required"] {
        assert_eq!(
            issues_of(
                kind,
                json!({ "operator": ">", "value": 10, "clear_margin": 5 })
            ),
            []
        );
        assert_eq!(
            issues_of(
                kind,
                json!({ "operator": "==", "value": 10, "clear_margin": 5 })
            ),
            at_leaf(kind, &[Reason::MarginOnEquality])
        );
        assert_eq!(
            issues_of(kind, json!({ "operator": ">", "value": 10, "minutes": 5 })),
            at_leaf(kind, &[Reason::UnknownField])
        );
    }
}

fn change(payload: Value) -> Vec<ParseError> {
    issues_of("glucose_change", payload)
}

fn count(extra: Value) -> Vec<ParseError> {
    let mut payload = json!({
        "reading": { "operator": "<", "value": 70 },
        "window_minutes": 20,
    });
    for (k, v) in extra.as_object().unwrap() {
        payload[k] = v.clone();
    }
    issues_of("glucose_count", payload)
}

#[test]
fn a_window_is_five_minutes_to_three_hours() {
    for minutes in [5, 15, 180] {
        assert_eq!(
            change(json!({ "operator": "<=", "value": -30, "window_minutes": minutes })),
            vec![],
            "{minutes}"
        );
    }
    for minutes in [json!(4), json!(0), json!(-15), json!(181), json!(1440)] {
        assert_eq!(
            change(json!({ "operator": "<=", "value": -30, "window_minutes": minutes })),
            at_leaf("glucose_change", &[Reason::WindowOutOfRange]),
            "{minutes}"
        );
    }
    assert_eq!(
        change(json!({ "operator": "<=", "value": -30, "window_minutes": 15.5 })),
        at_leaf("glucose_change", &[Reason::InvalidField("window_minutes")])
    );
    assert_eq!(
        change(json!({ "operator": "<=", "value": -30 })),
        at_leaf("glucose_change", &[Reason::FieldMissing("window_minutes")])
    );
    assert_eq!(
        issues_of(
            "glucose_extreme",
            json!({ "of": "max", "operator": ">", "value": 250, "window_minutes": 200 })
        ),
        at_leaf("glucose_extreme", &[Reason::WindowOutOfRange])
    );
}

#[test]
fn an_extreme_names_min_or_max() {
    let extreme = |of: Value| {
        issues_of(
            "glucose_extreme",
            json!({ "of": of, "operator": ">", "value": 250, "window_minutes": 120 }),
        )
    };
    assert_eq!(extreme(json!("min")), vec![]);
    assert_eq!(extreme(json!("max")), vec![]);
    assert_eq!(
        extreme(json!("Max")),
        at_leaf("glucose_extreme", &[Reason::UnknownValue("of")])
    );
    assert_eq!(
        extreme(json!(1)),
        at_leaf("glucose_extreme", &[Reason::InvalidField("of")])
    );
}

#[test]
fn a_count_takes_exactly_one_of_count_and_percent() {
    let tally = json!({ "operator": ">=", "value": 3 });
    assert_eq!(count(json!({ "count": tally })), vec![]);
    assert_eq!(count(json!({ "percent": tally })), vec![]);
    assert_eq!(
        count(json!({ "count": tally, "percent": tally })),
        at_leaf("glucose_count", &[Reason::SelectorConflict("percent")])
    );
    assert_eq!(
        count(json!({})),
        at_leaf("glucose_count", &[Reason::FieldMissing("count")])
    );
}

#[test]
fn a_count_is_a_whole_number_and_a_percent_is_zero_to_a_hundred() {
    let tally =
        |field: &str, value: Value| count(json!({ field: { "operator": ">=", "value": value } }));
    assert_eq!(tally("count", json!(0)), vec![]);
    assert_eq!(tally("count", json!(36)), vec![]);
    for bad in [json!(-1), json!(2.5)] {
        assert_eq!(
            tally("count", bad.clone()),
            at_leaf("glucose_count", &[Reason::InvalidField("count")]),
            "{bad}"
        );
    }
    for good in [json!(0), json!(33.3), json!(100)] {
        assert_eq!(tally("percent", good.clone()), vec![], "{good}");
    }
    for bad in [json!(-0.1), json!(100.5)] {
        assert_eq!(
            tally("percent", bad.clone()),
            at_leaf("glucose_count", &[Reason::InvalidField("percent")]),
            "{bad}"
        );
    }
}

#[test]
fn a_count_reads_its_comparisons_as_written() {
    assert_eq!(
        count(json!({ "count": { "operator": "at_least", "value": 3 } })),
        at_leaf("glucose_count", &[Reason::UnknownValue("count")])
    );
    assert_eq!(
        count(json!({ "count": { "operator": ">=", "value": 3, "Value": 4 } })),
        at_leaf("glucose_count", &[Reason::UnknownField])
    );
    assert_eq!(
        count(json!({ "count": { "operator": ">=" } })),
        at_leaf("glucose_count", &[Reason::FieldMissing("count")])
    );
    assert_eq!(
        count(json!({ "count": {} })),
        at_leaf("glucose_count", &[Reason::FieldMissing("count")])
    );
    assert_eq!(
        count(json!({ "count": 3 })),
        at_leaf("glucose_count", &[Reason::InvalidField("count")])
    );
    assert_eq!(
        issues_of(
            "glucose_count",
            json!({ "window_minutes": 20, "count": { "operator": ">=", "value": 3 } })
        ),
        at_leaf("glucose_count", &[Reason::FieldMissing("reading")])
    );
    assert_eq!(
        issues_of(
            "glucose_count",
            json!({ "reading": { "value": 70 }, "window_minutes": 20,
                "count": { "operator": ">=", "value": 3 } })
        ),
        at_leaf("glucose_count", &[Reason::FieldMissing("reading")])
    );
    assert_eq!(
        count(json!({ "count": { "operator": ">=", "value": 3 }, "clear_margin": 5 })),
        at_leaf("glucose_count", &[Reason::UnknownField])
    );
}

/// A problem with one operand leaves the problems between the others reported.
#[test]
fn a_problem_with_one_operand_hides_no_other_problem_of_its_condition() {
    use Reason as R;
    let tally = json!({ "operator": ">=", "value": 3 });
    let cases = [
        (
            "threshold",
            json!({ "operator": "==", "clear_margin": 5 }),
            vec![R::FieldMissing("value"), R::MarginOnEquality],
        ),
        (
            "iob",
            json!({ "operator": "==", "value": "2", "clear_margin": 5 }),
            vec![R::InvalidField("value"), R::MarginOnEquality],
        ),
        (
            "rate_of_change",
            json!({ "value": -2, "clear_margin": 5 }),
            vec![R::FieldMissing("operator"), R::MarginPastZero],
        ),
        (
            "rate_of_change",
            json!({ "operator": "==", "clear_margin": 5 }),
            vec![R::FieldMissing("value"), R::MarginOnEquality],
        ),
        (
            "glucose_change",
            json!({ "operator": "<=", "value": -30, "clear_margin": 31 }),
            vec![R::FieldMissing("window_minutes"), R::MarginPastZero],
        ),
        (
            "predicted",
            json!({ "operator": "<", "value": 70, "curve": "iob", "min_of": ["cob"] }),
            vec![
                R::FieldMissing("within_minutes"),
                R::SelectorConflict("min_of"),
            ],
        ),
        (
            "predicted",
            predicted(json!({ "curve": "ar2", "max_of": [] })),
            vec![
                R::UnknownValue("curve"),
                R::ListEmpty("max_of"),
                R::SelectorConflict("max_of"),
            ],
        ),
        (
            "predicted",
            json!({ "operator": "==", "value": 70, "clear_margin": 5, "curve": "iob",
                "min_of": ["cob"] }),
            vec![
                R::FieldMissing("within_minutes"),
                R::MarginOnEquality,
                R::SelectorConflict("min_of"),
            ],
        ),
        (
            "state_span_active",
            json!({ "category": "PumpMode" }),
            vec![R::FieldMissing("is_active"), R::PumpModeCategory],
        ),
        (
            "time_of_day",
            json!({ "from": "08:00", "to": "08:00", "timezone": "Nowhere" }),
            vec![R::InvalidField("timezone"), R::EmptyWindow],
        ),
        (
            "threshold",
            json!({ "operator": "<", "value": "70", "value_from": { "fact": "target_low" } }),
            vec![R::InvalidField("value"), R::LimitConflict],
        ),
        (
            "threshold",
            json!({ "value_from": { "fact": "latest_glucose", "offset": 1001 } }),
            vec![
                R::FieldMissing("operator"),
                R::OffsetOutOfRange,
                R::SelfReference,
            ],
        ),
        (
            "threshold",
            json!({ "operator": "<", "value": 70, "value_from": { "fact": "latest_glucose" } }),
            vec![R::LimitConflict, R::SelfReference],
        ),
        (
            "glucose_count",
            json!({ "reading": { "operator": "<", "value": 70 }, "window_minutes": 20,
                "count": { "operator": ">=", "value": 2.5 }, "percent": tally }),
            vec![R::InvalidField("count"), R::SelectorConflict("percent")],
        ),
        (
            "glucose_count",
            json!({ "reading": { "operator": "<", "value": 70 }, "window_minutes": 20,
                "count": { "value": 2.5 } }),
            vec![R::FieldMissing("count"), R::InvalidField("count")],
        ),
    ];
    for (kind, payload, reasons) in cases {
        assert_eq!(
            issues_of(kind, payload.clone()),
            at_leaf(kind, &reasons),
            "{kind} {payload}"
        );
    }
}

/// Two operands that both fail to read are not a problem between them.
#[test]
fn operands_that_do_not_read_have_no_problem_between_them() {
    assert_eq!(
        issues_of("time_of_day", json!({})),
        at_leaf(
            "time_of_day",
            &[Reason::FieldMissing("from"), Reason::FieldMissing("to")]
        )
    );
    assert_eq!(
        issues_of("rate_of_change", json!({ "clear_margin": 5 })),
        at_leaf(
            "rate_of_change",
            &[
                Reason::FieldMissing("operator"),
                Reason::FieldMissing("value")
            ]
        )
    );
}

// ---------------------------------------------------------------------------
// The schema a stored tree names at its root (§1.2)
// ---------------------------------------------------------------------------

/// Root `schema_version`s that are not exactly the JSON integer 2; `None` is
/// an absent one.
fn not_schema_2() -> Vec<Option<Value>> {
    vec![
        None,
        Some(Value::Null),
        Some(json!(1)),
        Some(json!("2")),
        Some(serde_json::from_str("2.0").unwrap()),
        Some(json!(3)),
        Some(json!(-2)),
        Some(json!([2])),
    ]
}

#[test]
fn a_body_root_that_does_not_name_schema_2_is_unsupported() {
    let body = json!({ "operator": "<", "value": 70 });
    for schema in not_schema_2() {
        let stored = named(body.clone(), schema.clone());
        let expected = vec![issue("threshold", Reason::UnsupportedSchema)];
        assert_eq!(validate_rule("threshold", &stored), expected, "{schema:?}");
        assert_eq!(
            parse_payload(ConditionKind::Threshold, &stored)
                .unwrap_err()
                .0,
            expected,
            "{schema:?}"
        );
    }
}

#[test]
fn a_node_root_that_does_not_name_schema_2_is_unsupported() {
    for schema in not_schema_2() {
        let stored = named(low(), schema.clone());
        assert_eq!(
            validate_node(&stored, AUTO_RESOLVE_ROOT),
            vec![issue(AUTO_RESOLVE_ROOT, Reason::UnsupportedSchema)],
            "{schema:?}"
        );
        assert_eq!(
            Node::parse(&stored).unwrap_err().0,
            vec![issue("threshold", Reason::UnsupportedSchema)],
            "{schema:?}"
        );
    }
}

#[test]
fn an_unsupported_schema_is_the_only_issue_whatever_else_is_wrong() {
    let body = json!({ "operator": "xor", "note": 1, "conditions": [
        { "type": "warp_drive" },
        null,
        { "type": "threshold", "threshold": {} },
        { "type": "not", "not": {} }
    ]});
    assert!(validate_body("composite", &body).len() > 1);
    for schema in not_schema_2() {
        let issues = validate_rule("composite", &named(body.clone(), schema.clone()));
        assert_eq!(
            issues,
            vec![issue("composite", Reason::UnsupportedSchema)],
            "{schema:?}"
        );
        assert_eq!(issues[0].reason.code(), "unsupported_schema");
        assert_eq!(issues[0].reason.field(), Some(SCHEMA_VERSION));
    }
    for node in [
        composite("xor", body["conditions"].clone()),
        json!({ "type": "warp_drive" }),
        json!({ "threshold": { "operator": "<", "value": 70 } }),
        json!({ "type": "threshold", "threshold": { "operator": "<" }, "note": 1 }),
    ] {
        assert!(!validate_tree(&node, SNOOZE_ROOT).is_empty(), "{node}");
        for schema in not_schema_2() {
            assert_eq!(
                validate_node(&named(node.clone(), schema.clone()), SNOOZE_ROOT),
                vec![issue(SNOOZE_ROOT, Reason::UnsupportedSchema)],
                "{node} {schema:?}"
            );
        }
    }
}

#[test]
fn a_schema_version_below_the_root_is_an_unknown_field() {
    let marked_low = rooted(low());
    assert_eq!(
        validate_tree(
            &composite("and", json!([low(), marked_low])),
            AUTO_RESOLVE_ROOT
        ),
        vec![issue("auto_resolve[1].threshold", Reason::UnknownField)]
    );
    assert_eq!(
        validate_tree(
            &json!({ "type": "not", "not": { "child": marked_low } }),
            SNOOZE_ROOT
        ),
        vec![issue("snooze[0].threshold", Reason::UnknownField)]
    );
    assert_eq!(
        validate_body("not", &json!({ "child": marked_low })),
        vec![issue("not[0].threshold", Reason::UnknownField)]
    );
    assert_eq!(
        validate_body(
            "sustained",
            &json!({ "minutes": 5, "child": { "type": "not", "not": { "child": marked_low } } })
        ),
        vec![issue("sustained[0].not[0].threshold", Reason::UnknownField)]
    );
    let payload_marked = json!({ "type": "threshold",
        "threshold": { "operator": "<", "value": 70, "schema_version": 2 } });
    assert_eq!(
        validate_tree(&payload_marked, AUTO_RESOLVE_ROOT),
        vec![issue(AUTO_RESOLVE_ROOT, Reason::UnknownField)]
    );
}

#[test]
fn schema_2_at_a_body_root_and_a_node_root_reads() {
    let body = json!({ "schema_version": 2, "operator": "<", "value": 70 });
    assert_eq!(validate_rule("threshold", &body), vec![]);
    assert!(parse_payload(ConditionKind::Threshold, &body).is_ok());
    let node = json!({ "schema_version": 2, "type": "threshold",
        "threshold": { "operator": "<", "value": 70 } });
    assert_eq!(validate_node(&node, AUTO_RESOLVE_ROOT), vec![]);
    assert!(Node::parse(&node).is_ok());
    let text = r#"{"type":"not","not":{"child":{"type":"iob","iob":{"operator":">","value":1}}},"schema_version":2}"#;
    let parsed: Value = serde_json::from_str(text).unwrap();
    assert_eq!(validate_node(&parsed, SNOOZE_ROOT), vec![]);
}

#[test]
fn a_rule_whose_body_names_no_schema_is_skipped_and_its_auto_resolve_never_resolves() {
    let mut state = EngineState::new();
    let mut unnamed = rule(json!({ "operator": "and", "conditions": [low()] }));
    unnamed.condition_params = named(unnamed.condition_params, None);
    let outcome = evaluate_rule(&unnamed, &reading(60), now(), &mut state, true);
    assert!(outcome.evaluation.is_none());
    assert!(state.tracker.active_excursion_id(unnamed.id).is_none());

    let mut resolving = rule(json!({ "operator": "and", "conditions": [low()] }));
    resolving.auto_resolve_enabled = true;
    resolving.auto_resolve_params = Some(named(
        json!({ "type": "threshold", "threshold": { "operator": "<", "value": 100 } }),
        Some(json!(1)),
    ));
    let outcome = evaluate_rule(&resolving, &reading(60), now(), &mut state, true);
    assert!(outcome.evaluation.is_some_and(|e| !e.auto_resolved));
    assert!(state.tracker.active_excursion_id(resolving.id).is_some());
}

fn trend_falling() -> Value {
    json!({ "type": "trend", "trend": { "bucket": "falling" } })
}

#[test]
fn snooze_conditions_that_all_name_schema_2_read_as_one_composite_naming_it() {
    let tree = snooze_tree(&[rooted(low()), rooted(trend_falling())]);
    assert_eq!(
        tree,
        json!({ "schema_version": 2, "type": "composite", "composite": {
            "operator": "and", "conditions": [low(), trend_falling()] } })
    );
    for child in tree["composite"]["conditions"].as_array().unwrap() {
        assert!(child.get(SCHEMA_VERSION).is_none(), "{child}");
    }
    assert_eq!(validate_node(&tree, SNOOZE_ROOT), vec![]);
}

#[test]
fn one_snooze_condition_without_schema_2_leaves_the_composite_naming_none() {
    for schema in not_schema_2() {
        let tree = snooze_tree(&[rooted(low()), named(trend_falling(), schema.clone())]);
        assert!(tree.get(SCHEMA_VERSION).is_none(), "{schema:?}");
        assert_eq!(
            tree["composite"]["conditions"],
            json!([low(), trend_falling()]),
            "{schema:?}"
        );
        assert_eq!(
            validate_node(&tree, SNOOZE_ROOT),
            vec![issue(SNOOZE_ROOT, Reason::UnsupportedSchema)],
            "{schema:?}"
        );
    }
}

#[test]
fn a_snooze_condition_that_is_not_an_object_is_passed_through() {
    let tree = snooze_tree(&[rooted(low()), json!(5), Value::Null]);
    assert_eq!(tree["composite"]["conditions"], json!([low(), 5, null]));
    assert!(tree.get(SCHEMA_VERSION).is_none());
    assert_eq!(
        validate_node(&tree, SNOOZE_ROOT),
        vec![issue(SNOOZE_ROOT, Reason::UnsupportedSchema)]
    );
    assert_eq!(
        validate_node(&rooted(tree), SNOOZE_ROOT),
        vec![
            issue("snooze[1].", Reason::NotAnObject),
            issue("snooze[2].", Reason::ConditionMissing),
        ]
    );
}

#[test]
fn no_snooze_conditions_read_as_an_empty_composite_naming_schema_2() {
    let tree = snooze_tree(&[]);
    assert_eq!(tree[SCHEMA_VERSION], json!(2));
    assert_eq!(
        validate_node(&tree, SNOOZE_ROOT),
        vec![issue(SNOOZE_ROOT, Reason::ListEmpty("conditions"))]
    );
}

/// Only a tree's root names its schema: inside a payload it is a field like
/// any other the engine does not know.
#[test]
fn a_schema_version_inside_a_payload_is_an_unknown_field() {
    let limit = json!({ "operator": "<",
        "value_from": { "fact": "target_low", "schema_version": 2 } });
    let count = json!({ "window_minutes": 30,
        "reading": { "operator": "<", "value": 70 },
        "count": { "operator": ">=", "value": 2, "schema_version": 2 } });
    for (kind, payload) in [("threshold", limit), ("glucose_count", count)] {
        let codes: Vec<&str> = issues_of(kind, payload)
            .iter()
            .map(|e| e.reason.code())
            .collect();
        assert_eq!(codes, ["unknown_field"], "{kind}");
    }
}
