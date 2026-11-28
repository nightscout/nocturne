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

use crate::envelope::{WireTracker, ok, read_request, tracker_json};

/// The tracker is per rule; the calls carry one rule's state, so any fixed
/// key serves.
const RULE: Uuid = Uuid::nil();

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
}

#[derive(Deserialize)]
struct CloseElapsedRequest {
    schema_version: i64,
    #[serde(default)]
    tracker: Option<WireTracker>,
    now: DateTime<Utc>,
}

fn restore(wire: Option<&WireTracker>, now: DateTime<Utc>) -> Result<ExcursionTracker, String> {
    check_timestamp(now, "now")?;
    let mut tracker = ExcursionTracker::new();
    if let Some(wire) = wire {
        wire.restore(&mut tracker, RULE)?;
    }
    Ok(tracker)
}

fn respond(transition: Transition, tracker: &ExcursionTracker) -> Value {
    ok(json!({
        "transition": transition.to_json(),
        "tracker": tracker_json(tracker, RULE),
    }))
}

/// One evaluation's `condition_met` (and, awaiting re-arm, its
/// `auto_resolve_met`) through the state machine.
pub(crate) fn process(request_json: &str) -> Result<Value, String> {
    let req: ProcessRequest = read_request(request_json, |r: &ProcessRequest| r.schema_version)?;
    let mut tracker = restore(req.tracker.as_ref(), req.now)?;
    let transition =
        tracker.process_evaluation(RULE, req.condition_met, req.auto_resolve_met, req.now);
    Ok(respond(transition, &tracker))
}

/// Closes the excursion, if there is one, from any state (§6.2).
pub(crate) fn force_close(request_json: &str) -> Result<Value, String> {
    let req: ForceCloseRequest =
        read_request(request_json, |r: &ForceCloseRequest| r.schema_version)?;
    let reason = CloseReason::from_wire(&req.reason)
        .ok_or_else(|| format!("unknown close reason '{}'", req.reason.escape_default()))?;
    let mut tracker = restore(req.tracker.as_ref(), req.now)?;
    let transition = tracker.force_close(RULE, reason, req.now);
    Ok(respond(transition, &tracker))
}

/// Closes an excursion whose hysteresis window has elapsed (§6.1).
pub(crate) fn close_elapsed_hysteresis(request_json: &str) -> Result<Value, String> {
    let req: CloseElapsedRequest =
        read_request(request_json, |r: &CloseElapsedRequest| r.schema_version)?;
    let mut tracker = restore(req.tracker.as_ref(), req.now)?;
    let transition = tracker.close_elapsed_hysteresis(RULE, req.now);
    Ok(respond(transition, &tracker))
}

/// One action on the open excursion's lifecycle (§6.5). A refusal is a
/// transition, not an error. A snooze whose end falls outside the supported
/// instant range is an error.
pub(crate) fn act(request_json: &str) -> Result<Value, String> {
    let req: ActRequest = read_request(request_json, |r: &ActRequest| r.schema_version)?;
    let mut tracker = restore(req.tracker.as_ref(), req.now)?;
    let outcome = tracker.act(RULE, &req.action, req.now);
    if let Some(until) = tracker.state(RULE).and_then(|s| s.lifecycle.snoozed_until) {
        check_timestamp(until, "snoozed_until")?;
    }
    let mut response = Map::new();
    response.insert("transition".into(), outcome.to_json());
    if req.action.policy().is_some_and(|p| p.malformed) {
        response.insert("malformed_policy".into(), true.into());
    }
    response.insert("tracker".into(), tracker_json(&tracker, RULE));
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
