//! The tracker entry points, documented in the crate `README.md`: the
//! excursion state machine (engine-semantics.md §6) driven without a
//! condition tree, and the open excursion's lifecycle (§6.5), over the same
//! `tracker` state object `evaluate` threads.

use chrono::{DateTime, Utc};
use serde::Deserialize;
use serde_json::{Map, Value, json};
use uuid::Uuid;

use nocturne_alerts_core::context::check_timestamp;
use nocturne_alerts_core::excursion::{CloseReason, ExcursionTracker, Transition};
use nocturne_alerts_core::lifecycle::{Action, SnoozePolicy};
use nocturne_alerts_core::renotify::Renotify;
use nocturne_alerts_core::supersession::Supersession;

use crate::envelope::{WireTracker, ok, read_request, superseded_by_json, tracker_json};

#[derive(Deserialize)]
struct ProcessRequest {
    schema_version: i64,
    /// Absent or null: never evaluated.
    #[serde(default)]
    tracker: Option<WireTracker>,
    condition_met: bool,
    /// The auto-resolve tree this evaluation; read only while awaiting
    /// re-arm, and absent is false.
    #[serde(default)]
    auto_resolve_met: bool,
    now: DateTime<Utc>,
    /// The tracker's rule, which `supersession` needs.
    #[serde(default)]
    rule_id: Option<Uuid>,
    /// The relation and the open set an opening reads (engine-semantics.md
    /// §6.5.6); absent, the rule is not silent.
    #[serde(default)]
    supersession: Option<Supersession>,
    /// The rule's `renotify`, whose repeat clock an opening starts
    /// (engine-semantics.md §6.5.7); absent, it has none.
    #[serde(default)]
    renotify: Option<Renotify>,
}

#[derive(Deserialize)]
struct ForceCloseRequest {
    schema_version: i64,
    #[serde(default)]
    tracker: Option<WireTracker>,
    reason: String,
    now: DateTime<Utc>,
}

#[derive(Deserialize)]
struct ActRequest {
    schema_version: i64,
    #[serde(default)]
    tracker: Option<WireTracker>,
    action: Action,
    now: DateTime<Utc>,
    /// The tracker's rule, which an action that reads a supersession needs.
    #[serde(default)]
    rule_id: Option<Uuid>,
    /// The rule's `renotify`, which a re-notification reads for its level
    /// and its clock and a `repeat` for its interval.
    #[serde(default)]
    renotify: Option<Renotify>,
}

#[derive(Deserialize)]
struct CloseElapsedRequest {
    schema_version: i64,
    #[serde(default)]
    tracker: Option<WireTracker>,
    now: DateTime<Utc>,
}

/// The key a call keeps its one rule's tracker under: the rule's id, which a
/// supersession reads, else any fixed key.
fn rule_key(rule_id: Option<Uuid>, reads_supersession: bool) -> Result<Uuid, String> {
    match rule_id {
        Some(id) => Ok(id),
        None if reads_supersession => Err("a supersession needs rule_id".into()),
        None => Ok(Uuid::nil()),
    }
}

fn restore(
    wire: Option<&WireTracker>,
    now: DateTime<Utc>,
    rule: Uuid,
) -> Result<ExcursionTracker, String> {
    check_timestamp(now, "now")?;
    let mut tracker = ExcursionTracker::new();
    if let Some(wire) = wire {
        wire.restore(&mut tracker, rule)?;
    }
    Ok(tracker)
}

fn respond(transition: Transition, tracker: &ExcursionTracker, rule: Uuid) -> Map<String, Value> {
    let mut response = Map::new();
    response.insert("transition".into(), transition.to_json());
    response.insert("tracker".into(), tracker_json(tracker, rule));
    response
}

/// One evaluation's `condition_met` (and, awaiting re-arm, its
/// `auto_resolve_met`) through the state machine.
pub(crate) fn process(request_json: &str) -> Result<Value, String> {
    let req: ProcessRequest = read_request(request_json, |r: &ProcessRequest| r.schema_version)?;
    let rule = rule_key(req.rule_id, req.supersession.is_some())?;
    let mut tracker = restore(req.tracker.as_ref(), req.now, rule)?;
    let transition =
        tracker.process_evaluation(rule, req.condition_met, req.auto_resolve_met, req.now);
    let supersession = req.supersession.unwrap_or_default();
    let transition = tracker.silence_opening(rule, transition, &supersession, req.now);
    tracker.start_renotify_clock(rule, transition, req.renotify.as_ref(), req.now);
    let mut response = respond(transition, &tracker, rule);
    if transition.silent {
        superseded_by_json(&supersession, rule, &mut response);
    }
    Ok(ok(Value::Object(response)))
}

/// Closes the excursion, if there is one, from any state (§6.2).
pub(crate) fn force_close(request_json: &str) -> Result<Value, String> {
    let req: ForceCloseRequest =
        read_request(request_json, |r: &ForceCloseRequest| r.schema_version)?;
    let reason = CloseReason::from_wire(&req.reason)
        .ok_or_else(|| format!("unknown close reason '{}'", req.reason.escape_default()))?;
    let rule = Uuid::nil();
    let mut tracker = restore(req.tracker.as_ref(), req.now, rule)?;
    let transition = tracker.force_close(rule, reason, req.now);
    Ok(ok(Value::Object(respond(transition, &tracker, rule))))
}

/// Closes an excursion whose hysteresis window has elapsed (§6.1).
pub(crate) fn close_elapsed_hysteresis(request_json: &str) -> Result<Value, String> {
    let req: CloseElapsedRequest =
        read_request(request_json, |r: &CloseElapsedRequest| r.schema_version)?;
    let rule = Uuid::nil();
    let mut tracker = restore(req.tracker.as_ref(), req.now, rule)?;
    let transition = tracker.close_elapsed_hysteresis(rule, req.now);
    Ok(ok(Value::Object(respond(transition, &tracker, rule))))
}

/// One action on the open excursion's lifecycle (§6.5). A refusal is a
/// transition, not an error. A snooze whose end falls outside the supported
/// instant range is an error.
pub(crate) fn act(request_json: &str) -> Result<Value, String> {
    let req: ActRequest = read_request(request_json, |r: &ActRequest| r.schema_version)?;
    let rule = rule_key(req.rule_id, req.action.supersession().is_some())?;
    let mut tracker = restore(req.tracker.as_ref(), req.now, rule)?;
    let outcome = tracker.act(rule, &req.action, req.renotify.as_ref(), req.now);
    if let Some(until) = tracker.state(rule).and_then(|s| s.lifecycle.snoozed_until) {
        check_timestamp(until, "snoozed_until")?;
    }
    let mut response = Map::new();
    response.insert("transition".into(), outcome.to_json());
    if req.action.policy().is_some_and(|p| p.malformed) {
        response.insert("malformed_policy".into(), true.into());
    }
    response.insert("tracker".into(), tracker_json(&tracker, rule));
    if tracker
        .state(rule)
        .is_some_and(|s| s.lifecycle.silenced_since.is_some())
        && let Some(supersession) = req.action.supersession()
    {
        superseded_by_json(supersession, rule, &mut response);
    }
    Ok(ok(Value::Object(response)))
}

#[derive(Deserialize)]
struct PolicyRequest {
    schema_version: i64,
    /// The rule's `client_configuration`, as stored text or an object;
    /// absent or null is the default policy.
    #[serde(default)]
    client_configuration: Option<Value>,
}

/// A rule's snooze policy as the lifecycle reads it (§6.5), so a host that
/// shows or validates it reads the same fields and defaults.
pub(crate) fn snooze_policy(request_json: &str) -> Result<Value, String> {
    let req: PolicyRequest = read_request(request_json, |r: &PolicyRequest| r.schema_version)?;
    let policy = SnoozePolicy::parse(req.client_configuration.as_ref());
    Ok(ok(json!({ "policy": policy.to_json() })))
}
