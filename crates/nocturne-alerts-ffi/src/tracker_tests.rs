//! The tracker entry points through the C ABI: each transition, the envelope
//! errors, and equivalence with the tracker `evaluate` drives, across the
//! golden corpus.

use std::fs;
use std::path::PathBuf;

use chrono::DateTime;
use nocturne_alerts_core::excursion::HOLD_BOUND;
use serde_json::{Map, Value, json};

use crate::tests::{
    UNEVALUABLE_RULE, assert_error, call_json, evaluate, load_scenario, scenario_paths,
};
use crate::{
    nocturne_alerts_snooze_policy, nocturne_alerts_snooze_trend_history_ms,
    nocturne_alerts_tracker_act, nocturne_alerts_tracker_close_elapsed_hysteresis,
    nocturne_alerts_tracker_force_close, nocturne_alerts_tracker_process,
};

fn process(request: &Value) -> Value {
    call_json(nocturne_alerts_tracker_process, &request.to_string())
}

fn force_close(request: &Value) -> Value {
    call_json(nocturne_alerts_tracker_force_close, &request.to_string())
}

fn act(request: &Value) -> Value {
    call_json(nocturne_alerts_tracker_act, &request.to_string())
}

fn close_elapsed(request: &Value) -> Value {
    call_json(
        nocturne_alerts_tracker_close_elapsed_hysteresis,
        &request.to_string(),
    )
}

fn process_at(tracker: &Value, met: bool, now: &str) -> Value {
    let response = process(&json!({
        "schema_version": 1,
        "tracker": tracker,
        "condition_met": met,
        "now": now,
    }));
    assert_eq!(response["ok"], json!(true), "{}", response["error"]);
    response
}

#[test]
fn process_opens_continues_and_enters_hysteresis() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    assert_eq!(
        opened["transition"],
        json!({ "type": "opened", "excursion_ordinal": 1 })
    );
    assert_eq!(
        opened["tracker"],
        json!({
            "state": "active",
            "active_excursion_ordinal": 1,
            "updated_at": "2026-01-05T12:00:00Z",
            "last_excursion_ordinal": 1,
        })
    );

    let continues = process_at(&opened["tracker"], true, "2026-01-05T12:05:00Z");
    assert_eq!(
        continues["transition"],
        json!({ "type": "continues", "excursion_ordinal": 1 })
    );

    let entered = process_at(&continues["tracker"], false, "2026-01-05T12:10:00Z");
    assert_eq!(
        entered["transition"],
        json!({ "type": "hysteresis_started", "excursion_ordinal": 1 })
    );
    assert_eq!(
        entered["tracker"]["hysteresis_started_at"],
        json!("2026-01-05T12:10:00Z")
    );
}

#[test]
fn a_stored_confirming_state_reads_as_idle() {
    let stored = json!({
        "state": "confirming",
        "updated_at": "2026-01-05T11:55:00Z",
        "last_excursion_ordinal": 6,
    });

    let quiet = process_at(&stored, false, "2026-01-05T12:00:00Z");
    assert_eq!(quiet["transition"], json!({ "type": "none" }));
    assert_eq!(quiet["tracker"]["state"], json!("idle"));

    let fires = process_at(&stored, true, "2026-01-05T12:00:00Z");
    assert_eq!(
        fires["transition"],
        json!({ "type": "opened", "excursion_ordinal": 7 })
    );
    assert_eq!(fires["tracker"]["state"], json!("active"));
}

#[test]
fn force_close_reports_the_excursion_it_closed() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let closed = force_close(&json!({
        "schema_version": 1,
        "tracker": opened["tracker"],
        "reason": "manual",
        "now": "2026-01-05T12:03:00Z",
    }));
    assert_eq!(closed["ok"], json!(true));
    assert_eq!(
        closed["transition"],
        json!({ "type": "closed", "excursion_ordinal": 1, "close_reason": "manual" })
    );
    assert_eq!(
        closed["tracker"],
        json!({
            "state": "idle",
            "updated_at": "2026-01-05T12:03:00Z",
            "last_excursion_ordinal": 1,
        })
    );
}

fn process_resolving(tracker: &Value, met: bool, auto_resolve_met: bool, now: &str) -> Value {
    let response = process(&json!({
        "schema_version": 1,
        "tracker": tracker,
        "condition_met": met,
        "auto_resolve_met": auto_resolve_met,
        "now": now,
    }));
    assert_eq!(response["ok"], json!(true), "{}", response["error"]);
    response
}

#[test]
fn an_auto_resolve_close_round_trips_awaiting_rearm_until_either_tree_is_false() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let closed = force_close(&json!({
        "schema_version": 1,
        "tracker": opened["tracker"],
        "reason": "auto",
        "now": "2026-01-05T12:00:00Z",
    }));
    assert_eq!(closed["tracker"]["awaiting_rearm"], json!(true));

    let held = process_resolving(&closed["tracker"], true, true, "2026-01-05T12:00:30Z");
    assert_eq!(held["transition"], json!({ "type": "none" }));
    assert_eq!(held["tracker"]["awaiting_rearm"], json!(true));

    let rearmed = process_resolving(&held["tracker"], false, true, "2026-01-05T12:01:00Z");
    assert!(rearmed["tracker"].get("awaiting_rearm").is_none());
    let reopened = process_at(&rearmed["tracker"], true, "2026-01-05T12:01:30Z");
    assert_eq!(
        reopened["transition"],
        json!({ "type": "opened", "excursion_ordinal": 2 })
    );

    let relapse = process_resolving(&held["tracker"], true, false, "2026-01-05T12:01:00Z");
    assert_eq!(
        relapse["transition"],
        json!({ "type": "opened", "excursion_ordinal": 2 })
    );
    assert!(relapse["tracker"].get("awaiting_rearm").is_none());

    let absent = process_at(&held["tracker"], true, "2026-01-05T12:01:00Z");
    assert_eq!(absent["transition"]["type"], json!("opened"));
}

#[test]
fn an_unknown_stored_state_reads_as_active_with_an_excursion_and_idle_without() {
    let stored = |excursion: Option<u32>| {
        let mut tracker = json!({
            "state": "firing",
            "updated_at": "2026-01-05T11:55:00Z",
            "hysteresis_started_at": "2026-01-05T11:50:00Z",
            "awaiting_rearm": true,
            "last_excursion_ordinal": 3,
        });
        if let Some(ordinal) = excursion {
            tracker["active_excursion_ordinal"] = json!(ordinal);
        }
        tracker
    };

    let idle = process_at(&stored(None), true, "2026-01-05T12:00:00Z");
    assert_eq!(
        idle["transition"],
        json!({ "type": "opened", "excursion_ordinal": 4 })
    );

    let active = process_at(&stored(Some(3)), false, "2026-01-05T12:00:00Z");
    assert_eq!(
        active["transition"],
        json!({ "type": "hysteresis_started", "excursion_ordinal": 3 })
    );
    assert_eq!(
        active["tracker"]["hysteresis_started_at"],
        json!("2026-01-05T12:00:00Z")
    );

    let closed = force_close(&json!({
        "schema_version": 1,
        "tracker": stored(Some(3)),
        "reason": "manual",
        "now": "2026-01-05T12:00:00Z",
    }));
    assert_eq!(
        closed["transition"],
        json!({ "type": "closed", "excursion_ordinal": 3, "close_reason": "manual" })
    );

    let swept = close_elapsed(&json!({
        "schema_version": 1,
        "tracker": stored(None),
        "now": "2026-01-05T12:00:00Z",
    }));
    assert_eq!(swept["transition"], json!({ "type": "none" }));
    assert_eq!(
        swept["tracker"],
        json!({
            "state": "idle",
            "updated_at": "2026-01-05T11:55:00Z",
            "last_excursion_ordinal": 3,
        })
    );
}

#[test]
fn force_close_without_an_excursion_changes_nothing() {
    let idle = process_at(&Value::Null, false, "2026-01-05T12:00:00Z");
    let response = force_close(&json!({
        "schema_version": 1,
        "tracker": idle["tracker"],
        "reason": "auto",
        "now": "2026-01-05T12:03:00Z",
    }));
    assert_eq!(response["transition"], json!({ "type": "none" }));
    assert_eq!(response["tracker"], idle["tracker"]);

    let never = force_close(&json!({
        "schema_version": 1,
        "reason": "auto",
        "now": "2026-01-05T12:03:00Z",
    }));
    assert_eq!(never["transition"], json!({ "type": "none" }));
    assert_eq!(never["tracker"], json!({}));
}

fn in_hysteresis(started_at: Option<&str>) -> Value {
    let mut tracker = json!({
        "state": "hysteresis",
        "active_excursion_ordinal": 4,
        "updated_at": "2026-01-05T12:10:00Z",
        "last_excursion_ordinal": 4,
    });
    if let Some(at) = started_at {
        tracker["hysteresis_started_at"] = json!(at);
    }
    tracker
}

fn close_elapsed_at(tracker: &Value, now: &str) -> Value {
    let response = close_elapsed(&json!({
        "schema_version": 1,
        "tracker": tracker,
        "now": now,
    }));
    assert_eq!(response["ok"], json!(true), "{}", response["error"]);
    response
}

/// A start beyond the tolerance ahead of `now` does not close; one within it
/// does (engine-semantics.md §5.4).
#[test]
fn close_elapsed_hysteresis_closes_at_the_window_end() {
    let tracker = in_hysteresis(Some("2026-01-05T12:40:00Z"));
    let held = close_elapsed_at(&tracker, "2026-01-05T12:34:59Z");
    assert_eq!(held["transition"], json!({ "type": "none" }));
    assert_eq!(held["tracker"], tracker);

    let closed = close_elapsed_at(&tracker, "2026-01-05T12:35:00Z");
    assert_eq!(
        closed["transition"],
        json!({ "type": "closed", "excursion_ordinal": 4, "close_reason": "hysteresis" })
    );
    assert_eq!(
        closed["tracker"],
        json!({
            "state": "idle",
            "updated_at": "2026-01-05T12:35:00Z",
            "last_excursion_ordinal": 4,
        })
    );
}

#[test]
fn close_elapsed_hysteresis_returns_the_adopted_start() {
    let held = close_elapsed_at(&in_hysteresis(None), "2026-01-05T12:04:00Z");
    assert_eq!(held["transition"], json!({ "type": "none" }));
    assert_eq!(
        held["tracker"]["hysteresis_started_at"],
        json!("2026-01-05T12:10:00Z")
    );
    let closed = close_elapsed_at(&held["tracker"], "2026-01-05T12:05:00Z");
    assert_eq!(closed["transition"]["type"], json!("closed"));
}

#[test]
fn close_elapsed_hysteresis_leaves_other_states_alone() {
    let active = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let response = close_elapsed_at(&active["tracker"], "2026-01-05T15:00:00Z");
    assert_eq!(response["transition"], json!({ "type": "none" }));
    assert_eq!(response["tracker"], active["tracker"]);
}

#[test]
fn tracker_entry_points_reject_unusable_requests() {
    let now = "2026-01-05T12:00:00Z";
    assert_error(
        &process(&json!({ "schema_version": 2, "condition_met": true, "now": now })),
        "unsupported schema_version 2",
    );
    assert_error(
        &process(&json!({ "schema_version": 1, "now": now })),
        "invalid request envelope",
    );
    assert_error(
        &process(&json!({
            "schema_version": 1,
            "tracker": { "state": "active" },
            "condition_met": true,
            "now": now,
        })),
        "tracker.updated_at is required",
    );
    assert_error(
        &force_close(&json!({ "schema_version": 1, "reason": "snoozed", "now": now })),
        "unknown close reason",
    );
    assert_error(
        &close_elapsed(&json!({
            "schema_version": 1,
            "now": "+10000-01-01T00:00:00Z",
        })),
        "now is outside the supported timestamp range",
    );
}

/// Whether the rule's enabled auto-resolve tree at the `auto_resolve` root,
/// against the timers before the tick, is anything but known false, which
/// is what keeps a re-arm hold; the body's timers sit under other roots, so
/// the order `evaluate` reads them in does not matter.
fn auto_resolve_not_false(
    rule: &Value,
    tick: &crate::tests::ScenarioTick,
    timers: Option<&Value>,
) -> bool {
    let node = &rule["auto_resolve_params"];
    if rule["auto_resolve_enabled"] != json!(true) || node.is_null() {
        return false;
    }
    let response = call_json(
        crate::nocturne_alerts_evaluate_node,
        &json!({
            "schema_version": 1,
            "rule_id": rule["id"],
            "node": node,
            "root": "auto_resolve",
            "context": tick.context,
            "now": tick.at,
            "timers": timers.cloned().unwrap_or_else(|| json!({})),
        })
        .to_string(),
    );
    response["ok"] == json!(true)
        && (response["value"] == json!(true) || response["unknown"] == json!(true))
}

/// Every corpus scenario, run through `evaluate` while a second tracker per
/// rule follows the same ticks through the tracker entry points: `process`
/// with the tick's root truth as `on_unknown` reads it (and, awaiting re-arm,
/// its auto-resolve truth), or `close_elapsed_hysteresis` for a root the rule
/// holds, then `force_close` when auto-resolve closed the excursion. The two
/// trackers and transitions must agree at every step. A held evaluation's
/// `held_since` is its own record, which no entry point makes, so the second
/// tracker takes it from `evaluate` before its close of an elapsed window, as
/// the engine records it first; from the hold's bound only `evaluate` decides
/// (§6.4), and the second tracker follows it.
#[test]
fn tracker_entry_points_follow_the_evaluate_tracker_across_the_corpus() {
    let paths = scenario_paths();
    assert!(paths.len() >= 100, "found {} corpus scenarios", paths.len());
    for path in &paths {
        let (scenario, _) = load_scenario(path);
        let mut timers: Map<String, Value> = Map::new();
        let mut via_evaluate: Map<String, Value> = Map::new();
        let mut via_entry_points: Map<String, Value> = Map::new();

        for tick in &scenario.ticks {
            for rule in &scenario.rules {
                let rule_id = rule["id"].as_str().expect("rule id").to_owned();
                let at = format!("scenario {} tick {} rule {rule_id}", scenario.name, tick.at);
                let tracker = via_evaluate
                    .get(&rule_id)
                    .cloned()
                    .unwrap_or_else(|| json!({}));
                let response = evaluate(&json!({
                    "schema_version": 1,
                    "rule": rule,
                    "context": tick.context,
                    "now": tick.at,
                    "timers": timers.get(&rule_id).cloned().unwrap_or_else(|| json!({})),
                    "tracker": tracker,
                    "include_leaves": false,
                }));
                if response["error"]
                    .as_str()
                    .is_some_and(|e| e.starts_with(UNEVALUABLE_RULE))
                {
                    continue;
                }
                assert_eq!(response["ok"], json!(true), "{at}: {}", response["error"]);
                let result = &response["result"];

                let shadow = via_entry_points
                    .get(&rule_id)
                    .cloned()
                    .unwrap_or_else(|| json!({}));
                let held_since = response["tracker"].get("held_since").cloned();
                let past_bound = held_since
                    .as_ref()
                    .and_then(Value::as_str)
                    .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                    .zip(DateTime::parse_from_rfc3339(&tick.at).ok())
                    .is_some_and(|(since, now)| now - since >= HOLD_BOUND);
                if result.get("unknown").is_some() && past_bound {
                    timers.insert(rule_id.clone(), response["timers"].clone());
                    via_evaluate.insert(rule_id.clone(), response["tracker"].clone());
                    via_entry_points.insert(rule_id, response["tracker"].clone());
                    continue;
                }
                let auto_resolve_met = shadow["awaiting_rearm"] == json!(true)
                    && auto_resolve_not_false(rule, tick, timers.get(&rule_id));
                let condition_met = match (result.get("unknown"), rule.get("on_unknown")) {
                    (None, _) => Some(result["root"].clone()),
                    (Some(_), Some(word)) if word == "met" => Some(json!(true)),
                    (Some(_), Some(word)) if word == "not_met" => Some(json!(false)),
                    (Some(_), _) => None,
                };
                let mut shadow = shadow;
                let held_since_now = held_since.clone().filter(|_| condition_met.is_none());
                if condition_met.is_none()
                    && let (Some(since), Some(t)) = (held_since, shadow.as_object_mut())
                {
                    if t.is_empty() {
                        t.insert("state".into(), json!("idle"));
                        t.insert(
                            "updated_at".into(),
                            response["tracker"]["updated_at"].clone(),
                        );
                    }
                    let instant = |v: Option<&Value>| {
                        v.and_then(Value::as_str)
                            .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                    };
                    let now = DateTime::parse_from_rfc3339(&tick.at).ok();
                    let starts_now = instant(Some(&since)) == now;
                    if starts_now && instant(t.get("updated_at")) > now {
                        t.insert("updated_at".into(), json!(tick.at));
                    }
                    t.insert("held_since".into(), since);
                }
                let processed = match condition_met {
                    Some(condition_met) => process(&json!({
                        "schema_version": 1,
                        "tracker": shadow,
                        "condition_met": condition_met,
                        "auto_resolve_met": auto_resolve_met,
                        "now": tick.at,
                        "renotify": rule.get("renotify"),
                    })),
                    None => close_elapsed(&json!({
                        "schema_version": 1,
                        "tracker": shadow,
                        "now": tick.at,
                    })),
                };
                assert_eq!(processed["ok"], json!(true), "{at}: {}", processed["error"]);
                assert_eq!(
                    processed["transition"]["type"], result["transition"],
                    "{at}"
                );
                assert_eq!(
                    processed["transition"].get("close_reason"),
                    result.get("close_reason"),
                    "{at}"
                );

                let mut after = processed["tracker"].clone();
                // Restoring drops a hold the clock going back left stale; the
                // engine records the hold after it restores the state.
                if let (Some(since), Some(t)) = (held_since_now, after.as_object_mut()) {
                    t.insert("held_since".into(), since);
                }
                if result["auto_resolved"] == json!(true) {
                    let closed = force_close(&json!({
                        "schema_version": 1,
                        "tracker": after,
                        "reason": "auto",
                        "now": tick.at,
                    }));
                    assert_eq!(closed["transition"]["type"], json!("closed"), "{at}");
                    after = closed["tracker"].clone();
                }
                if let Some(renotify) = rule.get("renotify") {
                    let repeat = act(&json!({
                        "schema_version": 1,
                        "tracker": after,
                        "action": { "type": "repeat" },
                        "now": tick.at,
                        "renotify": renotify,
                    }));
                    let expected = result.get("renotify").cloned().unwrap_or_else(|| {
                        if after.get("active_excursion_ordinal").is_some() {
                            json!({ "type": "none" })
                        } else {
                            json!({ "type": "refused", "refusal": "no_open_excursion" })
                        }
                    });
                    assert_eq!(repeat["transition"], expected, "{at}");
                    after = repeat["tracker"].clone();
                }
                assert_eq!(after, response["tracker"], "{at}");

                timers.insert(rule_id.clone(), response["timers"].clone());
                via_evaluate.insert(rule_id.clone(), response["tracker"].clone());
                via_entry_points.insert(rule_id, after);
            }
        }
    }
}

fn act_at(tracker: &Value, action: &Value, now: &str) -> Value {
    let response = act(&json!({
        "schema_version": 1,
        "tracker": tracker,
        "action": action,
        "now": now,
    }));
    assert_eq!(response["ok"], json!(true), "{}", response["error"]);
    response
}

#[test]
fn act_changes_only_the_lifecycle_and_a_refusal_is_not_an_error() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let acked = act_at(
        &opened["tracker"],
        &json!({ "type": "acknowledge" }),
        "2026-01-05T12:03:00Z",
    );
    assert_eq!(acked["transition"], json!({ "type": "acknowledged" }));
    assert_eq!(
        acked["tracker"],
        json!({
            "state": "active",
            "active_excursion_ordinal": 1,
            "last_excursion_ordinal": 1,
            "updated_at": "2026-01-05T12:00:00Z",
            "acknowledged_at": "2026-01-05T12:03:00Z",
        })
    );

    let refused = act_at(
        &Value::Null,
        &json!({ "type": "snooze", "minutes": 10 }),
        "2026-01-05T12:03:00Z",
    );
    assert_eq!(
        refused["transition"],
        json!({ "type": "refused", "refusal": "no_open_excursion" })
    );
    assert_eq!(refused["tracker"], json!({}));
}

#[test]
fn a_supersession_is_read_only_for_a_named_rule() {
    let lower = "00000000-0000-0000-0000-000000000002";
    let supersession = json!({
        "supersedes": { "00000000-0000-0000-0000-000000000001": [lower] },
        "open": ["00000000-0000-0000-0000-000000000001"],
    });
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let check = json!({ "type": "supersession", "supersession": supersession });
    assert_error(
        &act(&json!({
            "schema_version": 1,
            "tracker": opened["tracker"],
            "action": check,
            "now": "2026-01-05T12:01:00Z",
        })),
        "a supersession needs rule_id",
    );
    assert_error(
        &process(&json!({
            "schema_version": 1,
            "condition_met": true,
            "supersession": supersession,
            "now": "2026-01-05T12:00:00Z",
        })),
        "a supersession needs rule_id",
    );
    assert_error(
        &act(&json!({
            "schema_version": 1,
            "tracker": opened["tracker"],
            "rule_id": lower,
            "action": { "type": "supersession" },
            "now": "2026-01-05T12:01:00Z",
        })),
        "a supersession action needs supersession",
    );

    let silenced = act(&json!({
        "schema_version": 1,
        "tracker": opened["tracker"],
        "rule_id": lower,
        "action": check,
        "now": "2026-01-05T12:01:00Z",
    }));
    assert_eq!(silenced["transition"], json!({ "type": "silenced" }));
    assert_eq!(
        silenced["tracker"]["silenced_since"],
        json!("2026-01-05T12:01:00Z")
    );
}

#[test]
fn a_silence_names_the_open_rule_that_made_it() {
    let (higher, lower) = (
        "00000000-0000-0000-0000-000000000001",
        "00000000-0000-0000-0000-000000000002",
    );
    let relation = |muted: Value| {
        json!({ "supersedes": { higher: [lower] }, "open": [higher], "muted": muted,
                "severities": { higher: "critical", lower: "warning" } })
    };
    let open = |muted: Value| {
        process(&json!({
            "schema_version": 1,
            "condition_met": true,
            "rule_id": lower,
            "supersession": relation(muted),
            "now": "2026-01-05T12:00:00Z",
        }))
    };
    let check = |tracker: &Value, muted: Value| {
        act(&json!({
            "schema_version": 1,
            "tracker": tracker,
            "rule_id": lower,
            "action": { "type": "supersession", "supersession": relation(muted) },
            "now": "2026-01-05T12:01:00Z",
        }))
    };

    let silent = open(json!([]));
    assert_eq!(silent["superseded_by"], json!(higher));
    let released = check(&silent["tracker"], json!([higher]));
    assert_eq!(released["transition"]["released"], json!(true));
    assert!(released.get("superseded_by").is_none(), "{released}");

    let sent = open(json!([higher]));
    assert!(sent["transition"].get("silent").is_none(), "{sent}");
    assert!(sent.get("superseded_by").is_none(), "{sent}");
    let silenced = check(&sent["tracker"], json!([]));
    assert_eq!(silenced["transition"], json!({ "type": "silenced" }));
    assert_eq!(silenced["superseded_by"], json!(higher));
}

#[test]
fn the_lifecycle_rides_the_tracker_while_open_and_is_dropped_once_closed() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let snoozed = act_at(
        &opened["tracker"],
        &json!({ "type": "snooze", "minutes": 30, "client_configuration": "{}" }),
        "2026-01-05T12:01:00Z",
    );
    let continues = process_at(&snoozed["tracker"], true, "2026-01-05T12:02:00Z");
    assert_eq!(
        continues["tracker"]["snoozed_until"],
        json!("2026-01-05T12:31:00Z")
    );
    assert_eq!(continues["tracker"]["snooze_count"], json!(1));

    let mut stale = continues["tracker"].clone();
    stale["state"] = json!("idle");
    if let Some(fields) = stale.as_object_mut() {
        fields.remove("active_excursion_ordinal");
    }
    let idle = process_at(&stale, false, "2026-01-05T12:03:00Z");
    assert!(idle["tracker"].get("snoozed_until").is_none());
    assert!(idle["tracker"].get("snooze_count").is_none());

    let evaluated = evaluate(&json!({
        "schema_version": 1,
        "rule": {
            "id": "00000000-0000-0000-0000-000000000001",
            "condition_type": "threshold",
            "condition_params": { "schema_version": 2, "operator": "<", "value": 70 },
        },
        "context": {
            "latest_value": 60,
            "latest_timestamp": "2026-01-05T12:04:00Z",
            "last_reading_at": "2026-01-05T12:04:00Z",
        },
        "now": "2026-01-05T12:04:00Z",
        "tracker": continues["tracker"],
    }));
    assert_eq!(evaluated["ok"], json!(true), "{}", evaluated["error"]);
    assert_eq!(
        evaluated["tracker"]["snoozed_until"],
        json!("2026-01-05T12:31:00Z")
    );
}

#[test]
fn act_reports_a_partly_unreadable_policy() {
    let opened = process_at(&Value::Null, true, "2026-01-05T12:00:00Z");
    let snoozed = act_at(
        &opened["tracker"],
        &json!({
            "type": "snooze",
            "minutes": 5,
            "client_configuration": { "snooze": { "maxCount": "three" } },
        }),
        "2026-01-05T12:01:00Z",
    );
    assert_eq!(snoozed["malformed_policy"], json!(true));
    let clean = act_at(
        &opened["tracker"],
        &json!({ "type": "snooze", "minutes": 5 }),
        "2026-01-05T12:01:00Z",
    );
    assert!(clean.get("malformed_policy").is_none());
}

#[test]
fn act_rejects_unusable_requests() {
    let now = "2026-01-05T12:00:00Z";
    let opened = process_at(&Value::Null, true, now);
    let request = |action: Value| json!({ "schema_version": 1, "tracker": opened["tracker"], "action": action, "now": now });
    assert_error(
        &act(&request(json!({ "type": "mute" }))),
        "unknown action 'mute'",
    );
    assert_error(
        &act(&request(json!({ "type": "snooze" }))),
        "a snooze action needs minutes",
    );
    assert_error(
        &act(&request(json!({ "type": "snooze", "minutes": 0 }))),
        "a snooze action needs minutes above zero",
    );
    assert_error(
        &act(&request(json!({ "type": "snooze", "minutes": -5 }))),
        "invalid request envelope",
    );
    assert_error(
        &act(&request(json!({
            "type": "snooze_lapsed",
            "condition_type": "threshold",
            "conditions": "true",
        }))),
        "unknown conditions result 'true'",
    );
    assert_error(
        &act(&request(json!({ "type": "snooze_lapsed" }))),
        "a snooze_lapsed action needs condition_type",
    );
    assert_error(
        &act(&request(json!({ "type": "snooze", "minutes": u32::MAX }))),
        "snoozed_until is outside the supported timestamp range",
    );
    assert_error(
        &act(&json!({
            "schema_version": 1,
            "tracker": {
                "state": "active",
                "active_excursion_ordinal": 1,
                "updated_at": now,
                "snoozed_until": "+10000-01-01T00:00:00Z",
            },
            "action": { "type": "acknowledge" },
            "now": now,
        })),
        "tracker.snoozed_until is outside the supported timestamp range",
    );
}

#[test]
fn the_trend_history_covers_the_freshness_bound_and_the_long_slot() {
    assert_eq!(nocturne_alerts_snooze_trend_history_ms(), 1_470_000);
}

fn lifecycle_corpus_dir() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/Parity/AlertEngineCorpus/lifecycle")
        .canonicalize()
        .expect("lifecycle corpus directory exists")
}

/// The lifecycle corpus through the C ABI: each step is the request it names
/// with the tracker the previous response returned, and its snapshot is the
/// response's transition, its `malformed_policy`, and the tracker's state and
/// lifecycle.
#[test]
fn the_lifecycle_corpus_round_trips_through_the_c_abi() {
    let mut paths: Vec<PathBuf> = fs::read_dir(lifecycle_corpus_dir())
        .expect("read lifecycle corpus dir")
        .map(|e| e.expect("dir entry").path())
        .filter(|p| !p.to_string_lossy().ends_with(".expected.json"))
        .collect();
    paths.sort();
    assert!(
        paths.len() >= 20,
        "found {} lifecycle scenarios",
        paths.len()
    );
    for path in &paths {
        let scenario: Value =
            serde_json::from_str(&fs::read_to_string(path).expect("read")).expect("parse");
        let expected: Value = serde_json::from_str(
            &fs::read_to_string(path.with_extension("expected.json")).expect("read expected"),
        )
        .expect("parse expected");
        let mut tracker = Value::Null;
        let (mut timers, mut not_true) = (json!({}), json!({}));
        let steps = scenario["steps"].as_array().expect("steps");
        for (i, step) in steps.iter().enumerate() {
            let mut request = step.clone();
            let fields = request.as_object_mut().expect("step object");
            let call = fields.remove("call").expect("call");
            fields.insert("schema_version".into(), json!(1));
            fields.insert("tracker".into(), tracker.clone());
            let evaluates = call == "evaluate";
            if evaluates {
                fields.insert("timers".into(), timers.clone());
                fields.insert("not_true".into(), not_true.clone());
            }
            let response = match call.as_str().expect("call name") {
                "evaluate" => evaluate(&request),
                "tracker_process" => process(&request),
                "tracker_force_close" => force_close(&request),
                "tracker_close_elapsed_hysteresis" => close_elapsed(&request),
                "tracker_act" => act(&request),
                other => panic!("unknown call '{other}'"),
            };
            assert_eq!(response["ok"], json!(true), "{}", response["error"]);
            let mut projected = Map::new();
            if let Some(flag) = response.get("malformed_policy") {
                projected.insert("malformed_policy".into(), flag.clone());
            }
            if evaluates {
                projected.insert("result".into(), response["result"].clone());
                timers = response["timers"].clone();
                not_true = response["not_true"].clone();
            } else {
                projected.insert("transition".into(), response["transition"].clone());
            }
            let mut t = Map::new();
            for key in [
                "state",
                "acknowledged_at",
                "snoozed_until",
                "snooze_count",
                "silenced_since",
                "renotify_count",
                "renotify_from",
                "watched_until",
            ] {
                if let Some(v) = response["tracker"].get(key) {
                    t.insert(key.into(), v.clone());
                }
            }
            projected.insert("tracker".into(), Value::Object(t));
            assert_eq!(
                Value::Object(projected),
                expected["steps"][i],
                "{} step {i}",
                path.display()
            );
            tracker = response["tracker"].clone();
        }
    }
}

#[test]
fn snooze_policy_reads_each_field_and_defaults_the_unreadable_ones() {
    let read = |configuration: Value| {
        let response = call_json(
            nocturne_alerts_snooze_policy,
            &json!({ "schema_version": 1, "client_configuration": configuration }).to_string(),
        );
        assert_eq!(response["ok"], json!(true), "{}", response["error"]);
        response["policy"].clone()
    };
    assert_eq!(
        read(Value::Null),
        json!({
            "smart_snooze": false,
            "extend_minutes": 10,
            "max_count": 3,
            "conditions": "none",
            "malformed": false,
        })
    );
    assert_eq!(
        read(json!(
            r#"{"snooze":{"smartSnooze":true,"maxCount":"5","conditions":[{"type":"threshold"}]}}"#
        )),
        json!({
            "smart_snooze": true,
            "extend_minutes": 10,
            "max_count": 3,
            "conditions": "configured",
            "malformed": true,
        })
    );
    assert_eq!(
        read(json!({ "snooze": { "smartSnoozeExtendMinutes": 15, "conditions": "low" } })),
        json!({
            "smart_snooze": false,
            "extend_minutes": 15,
            "max_count": 3,
            "conditions": "unreadable",
            "malformed": true,
        })
    );
}

#[test]
fn a_repeat_reads_the_stored_clock_and_refuses_an_invalid_renotify() {
    let renotify = json!({ "interval_minutes": 10, "steps": [{ "after": 1, "level": 4 }] });
    let tracker = json!({
        "state": "active",
        "active_excursion_ordinal": 1,
        "updated_at": "2026-01-05T12:00:00Z",
        "renotify_count": 2,
        "renotify_from": "2026-01-05T12:05:00Z",
    });
    let repeat = |now: &str, renotify: &Value| {
        act(&json!({
            "schema_version": 1,
            "tracker": tracker,
            "now": now,
            "renotify": renotify,
            "action": { "type": "repeat" },
        }))
    };
    assert_eq!(
        repeat("2026-01-05T12:14:59Z", &renotify)["transition"],
        json!({ "type": "none" })
    );
    let due = repeat("2026-01-05T12:15:00Z", &renotify);
    assert_eq!(
        due["transition"],
        json!({ "type": "renotify", "interval": true, "count": 3, "level": 4 })
    );
    assert_eq!(due["tracker"]["renotify_count"], json!(3));
    assert_eq!(
        due["tracker"]["renotify_from"],
        json!("2026-01-05T12:15:00Z")
    );
    assert_eq!(
        repeat("2026-01-05T13:00:00Z", &Value::Null)["transition"],
        json!({ "type": "none" })
    );
    let invalid = repeat(
        "2026-01-05T12:15:00Z",
        &json!({ "interval_minutes": 5, "steps": [{ "after": 0, "level": 1 }] }),
    );
    assert_eq!(invalid["ok"], json!(false));
}

/// An acknowledged low over 70 from 12:00, evaluated at `now` on a reading of
/// that instant, with `fields` over the request's own.
fn acknowledged_low_at(now: &str, watched_until: Option<&str>, fields: &Value) -> Value {
    let mut request = json!({
        "schema_version": 1,
        "rule": {
            "id": "00000000-0000-0000-0000-000000000001",
            "condition_type": "threshold",
            "condition_params": { "schema_version": 2, "operator": "<", "value": 70 },
        },
        "context": { "latest_value": 60, "latest_timestamp": now, "last_reading_at": now },
        "now": now,
        "tracker": {
            "state": "active",
            "active_excursion_ordinal": 1,
            "updated_at": "2026-01-05T12:00:00Z",
            "acknowledged_at": "2026-01-05T12:01:00Z",
        },
    });
    if let Some(at) = watched_until {
        request["tracker"]["watched_until"] = json!(at);
    }
    if let (Some(request), Some(fields)) = (request.as_object_mut(), fields.as_object()) {
        request.extend(fields.clone());
    }
    evaluate(&request)
}

#[test]
fn a_state_stored_before_watched_until_measures_from_the_acknowledgement() {
    let none = json!({});
    let old = acknowledged_low_at("2026-01-05T12:40:00Z", None, &none);
    assert_eq!(old["result"]["acknowledgement_ended"], json!(true));
    assert_eq!(
        old["result"]["renotify"],
        json!({ "type": "renotify", "after_gap": true })
    );
    assert!(old["tracker"].get("acknowledged_at").is_none());

    let recent = acknowledged_low_at("2026-01-05T12:31:00Z", None, &none);
    assert!(recent["result"].get("acknowledgement_ended").is_none());
    assert_eq!(
        recent["tracker"]["watched_until"],
        json!("2026-01-05T12:31:00Z")
    );

    let watched = acknowledged_low_at("2026-01-05T12:40:00Z", Some("2026-01-05T12:35:00Z"), &none);
    assert!(watched["result"].get("acknowledgement_ended").is_none());
}

#[test]
fn arrivals_are_optional_and_checked() {
    let now = "2026-01-05T12:40:00Z";
    let since = Some("2026-01-05T12:05:00Z");
    let ended = |fields: Value| {
        let response = acknowledged_low_at(now, since, &fields);
        assert_eq!(response["ok"], json!(true), "{}", response["error"]);
        response["result"].get("acknowledgement_ended").is_some()
    };
    assert!(ended(json!({})));
    assert!(ended(json!({ "arrivals": null })));
    assert!(ended(json!({ "arrivals": [] })));
    assert!(!ended(json!({ "arrivals": [
        { "at": "2026-01-05T12:20:00Z", "received_at": "2026-01-05T12:40:00Z" },
    ] })));
    // Taken 31 minutes before it was received.
    assert!(ended(json!({ "arrivals": [
        { "at": "2026-01-05T12:09:00Z", "received_at": "2026-01-05T12:40:00Z" },
    ] })));

    assert_error(
        &acknowledged_low_at(
            now,
            since,
            &json!({ "arrivals": [{ "at": "2026-01-05T12:20:00Z" }] }),
        ),
        "missing field `received_at`",
    );
    assert_error(
        &acknowledged_low_at(now, Some("0000-01-01T00:00:00Z"), &json!({})),
        "tracker.watched_until is outside the supported timestamp range",
    );
}

#[test]
fn the_long_gap_is_thirty_minutes() {
    assert_eq!(crate::nocturne_alerts_long_gap_ms(), 30 * 60 * 1000);
}

/// "Below 70, unless a basal over 1 runs", at `now`; `basal` is what the
/// context says of it.
fn low_unless_a_basal(now: &str, basal: &Value, word: &str, tracker: &Value) -> Value {
    let mut context =
        json!({ "latest_value": 60, "latest_timestamp": now, "last_reading_at": now });
    if let (Some(context), Some(basal)) = (context.as_object_mut(), basal.as_object()) {
        context.extend(basal.clone());
    }
    evaluate(&json!({
        "schema_version": 1,
        "rule": {
            "id": "00000000-0000-0000-0000-000000000001",
            "condition_type": "composite",
            "condition_params": { "schema_version": 2, "operator": "and", "conditions": [
                { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
                { "type": "not", "not": { "child": {
                    "type": "temp_basal",
                    "temp_basal": { "metric": "rate", "operator": ">", "value": 1 },
                } } },
            ] },
            "temp_basal_unknown": word,
        },
        "context": context,
        "now": now,
        "tracker": tracker,
    }))
}

/// The tracker that a known basal left after an acknowledged low, through
/// `tracker_close_elapsed_hysteresis`, and the next doubt from it.
fn closed_by_a_basal() -> (Value, impl Fn(&Value) -> Value) {
    let doubt = json!({ "active_temp_basal_unknown": true });
    let opened = low_unless_a_basal("2026-01-05T12:00:00Z", &doubt, "not_met", &Value::Null);
    let answered = act(&json!({
        "schema_version": 1,
        "tracker": opened["tracker"],
        "action": { "type": "acknowledge" },
        "now": "2026-01-05T12:01:00Z",
    }));
    let over = json!({ "active_temp_basal": {
        "rate": 2, "scheduled_rate": 1, "started_at": "2026-01-05T11:00:00Z",
    } });
    let known = low_unless_a_basal(
        "2026-01-05T12:05:00Z",
        &over,
        "not_met",
        &answered["tracker"],
    );
    let closed = close_elapsed(&json!({
        "schema_version": 1,
        "tracker": known["tracker"],
        "now": "2026-01-05T12:05:00Z",
    }));
    (closed["tracker"].clone(), move |tracker: &Value| {
        low_unless_a_basal("2026-01-05T12:10:00Z", &doubt, "not_met", tracker)
    })
}

#[test]
fn through_doubt_is_threaded_as_it_is_and_one_that_cannot_be_read_sounds() {
    let (tracker, next) = closed_by_a_basal();
    assert_eq!(tracker["state"], json!("idle"));
    assert_eq!(tracker["through_doubt"]["answered_mgdl"], json!(60));
    let kept = next(&tracker);
    assert_eq!(kept["result"]["answer_kept"], json!(true));
    assert_eq!(
        kept["tracker"]["acknowledged_at"],
        json!("2026-01-05T12:01:00Z")
    );

    let unreadable = [
        ("whole", Value::Null),
        ("whole", json!("{}")),
        ("whole", json!([])),
        ("rule", json!("0")),
        ("rule", json!("0000000000000000")),
        ("at", json!("yesterday")),
        ("at", json!("0000-01-01T00:00:00Z")),
        ("mgdl", json!("60")),
        ("judged_at", Value::Null),
        ("before", json!({ "mgdl": 60 })),
        ("answered_mgdl", json!(true)),
        ("answer", json!({ "snooze_count": -1 })),
        (
            "answer",
            json!({ "acknowledged_at": "0000-01-01T00:00:00Z" }),
        ),
        ("answer", json!({})),
        ("answer", Value::Null),
    ];
    for (field, value) in unreadable {
        let mut stored = tracker.clone();
        if field == "whole" {
            stored["through_doubt"] = value.clone();
        } else {
            stored["through_doubt"][field] = value.clone();
        }
        let response = next(&stored);
        assert_eq!(response["ok"], json!(true), "{field} {value}");
        assert_eq!(
            response["result"]["transition"],
            json!("opened"),
            "{field} {value}"
        );
        assert!(
            response["result"].get("answer_kept").is_none(),
            "{field} {value}"
        );
        assert!(
            response["tracker"].get("acknowledged_at").is_none(),
            "{field} {value}"
        );
    }
}

#[test]
fn the_record_is_the_same_for_62_and_62_0() {
    let doubt = |latest: &str| {
        let mgdl: Value = serde_json::from_str(latest).unwrap();
        let context = json!({ "active_temp_basal_unknown": true, "latest_value": mgdl });
        let now = "2026-01-05T12:00:00Z";
        low_unless_a_basal(now, &context, "not_met", &Value::Null)["tracker"]["through_doubt"]
            .to_string()
    };
    assert!(doubt("62").contains(r#""mgdl":62,"#));
    assert_eq!(doubt("62"), doubt("62.0"));
}

#[test]
fn tracker_process_drops_through_doubt() {
    let (tracker, next) = closed_by_a_basal();
    let processed = process(&json!({
        "schema_version": 1,
        "tracker": tracker,
        "condition_met": false,
        "now": "2026-01-05T12:06:00Z",
    }));
    assert!(processed["tracker"].get("through_doubt").is_none());
    assert!(
        next(&processed["tracker"])["result"]
            .get("answer_kept")
            .is_none()
    );
}

#[test]
fn temp_basal_unknown_names_a_word() {
    assert_error(
        &low_unless_a_basal("2026-01-05T12:00:00Z", &json!({}), "met", &Value::Null),
        "unknown temp_basal_unknown 'met'",
    );
}
