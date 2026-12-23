//! Lifecycle corpus parity: every scenario in
//! `tests/Parity/AlertEngineCorpus/lifecycle/` must match its committed
//! `.expected.json` snapshot exactly. A scenario is one rule's tracker driven
//! by the tracker entry points' and `evaluate`'s requests in order; a step's
//! snapshot is its transition, or its evaluation's result, and the tracker's state and lifecycle after it. A new scenario
//! gets its snapshot from the engine under `NOCTURNE_CORPUS_BLESS=1`; a
//! committed snapshot is never rewritten.

#![allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    reason = "test code"
)]

use std::fs;
use std::path::{Path, PathBuf};

use chrono::{DateTime, Utc};
use serde::Deserialize;
use serde_json::{Map, Value};
use uuid::Uuid;

use nocturne_alerts_core::context::SensorContext;
use nocturne_alerts_core::engine::{EngineState, Rule, WireRule, evaluate_rule};
use nocturne_alerts_core::excursion::{CloseReason, ExcursionTracker};
use nocturne_alerts_core::lifecycle::Action;
use nocturne_alerts_core::long_gap::Arrival;
use nocturne_alerts_core::renotify::Renotify;
use nocturne_alerts_core::supersession::Supersession;

const RULE: Uuid = Uuid::nil();

#[derive(Deserialize)]
struct LifecycleScenarioFile {
    name: String,
    steps: Vec<Step>,
}

/// A tracker entry point's request without `schema_version` and `tracker`,
/// which the scenario threads, and with the entry point it is for.
#[derive(Deserialize)]
struct Step {
    call: String,
    now: DateTime<Utc>,
    #[serde(default)]
    condition_met: bool,
    #[serde(default)]
    auto_resolve_met: bool,
    #[serde(default)]
    reason: Option<String>,
    #[serde(default)]
    action: Option<Action>,
    /// The tracker's rule; a scenario that reads a supersession names it on
    /// every step.
    #[serde(default)]
    rule_id: Option<Uuid>,
    #[serde(default)]
    supersession: Option<Supersession>,
    /// The rule's `renotify`; a scenario that reads one names it on every
    /// step.
    #[serde(default)]
    renotify: Option<Renotify>,
    /// An `evaluate` step's rule, whose id is the tracker's.
    #[serde(default)]
    rule: Option<WireRule>,
    #[serde(default)]
    context: Option<SensorContext>,
    #[serde(default)]
    arrivals: Vec<Arrival>,
}

fn lifecycle_corpus_dir() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/Parity/AlertEngineCorpus/lifecycle")
        .canonicalize()
        .expect("lifecycle corpus directory exists")
}

/// One evaluation: its snapshot is the `evaluate` result.
fn evaluate(state: &mut EngineState, step: &Step) -> Value {
    let rule = step.rule.clone().expect("evaluate carries a rule");
    let rule = Rule::try_from(rule).expect("a usable rule");
    assert_eq!(rule.id, step.rule_id.unwrap_or(RULE), "one rule a scenario");
    let context = step.context.as_ref().expect("evaluate carries a context");
    state.supersession = step.supersession.clone().unwrap_or_default();
    state.arrivals.clone_from(&step.arrivals);
    evaluate_rule(&rule, context, step.now, state, false).to_json()
}

fn step(state: &mut EngineState, step: &Step) -> Value {
    let mut o = Map::new();
    let rule = step.rule_id.unwrap_or(RULE);
    if step.call == "evaluate" {
        o.insert("result".into(), evaluate(state, step));
        o.insert("tracker".into(), project(&state.tracker, rule));
        return Value::Object(o);
    }
    let tracker = &mut state.tracker;
    let transition = match step.call.as_str() {
        "tracker_process" => {
            let opened = tracker.process_evaluation(
                rule,
                step.condition_met,
                step.auto_resolve_met,
                step.now,
            );
            let opened = tracker.silence_opening(
                rule,
                opened,
                &step.supersession.clone().unwrap_or_default(),
                step.now,
            );
            tracker.start_renotify_clock(rule, opened, step.renotify.as_ref(), step.now);
            opened.to_json()
        }
        "tracker_force_close" => {
            let reason = step.reason.as_deref().expect("force_close names a reason");
            let reason = CloseReason::from_wire(reason).expect("known close reason");
            tracker.force_close(rule, reason, step.now).to_json()
        }
        "tracker_close_elapsed_hysteresis" => {
            tracker.close_elapsed_hysteresis(rule, step.now).to_json()
        }
        "tracker_act" => {
            let action = step.action.as_ref().expect("tracker_act carries an action");
            if action.policy().is_some_and(|p| p.malformed) {
                o.insert("malformed_policy".into(), true.into());
            }
            tracker
                .act(rule, action, step.renotify.as_ref(), step.now)
                .to_json()
        }
        other => panic!("unknown call '{other}'"),
    };
    o.insert("transition".into(), transition);
    o.insert("tracker".into(), project(tracker, rule));
    Value::Object(o)
}

fn project(tracker: &ExcursionTracker, rule: Uuid) -> Value {
    let mut t = Map::new();
    if let Some(state) = tracker.state(rule) {
        t.insert("state".into(), state.state.wire().into());
        state.lifecycle.write(&mut t);
    }
    Value::Object(t)
}

fn run(path: &Path) -> Result<(), String> {
    let scenario: LifecycleScenarioFile =
        serde_json::from_str(&fs::read_to_string(path).expect("read scenario"))
            .unwrap_or_else(|e| panic!("parse {}: {e}", path.display()));
    let mut state = EngineState::new();
    let steps: Vec<Value> = scenario.steps.iter().map(|s| step(&mut state, s)).collect();
    let mut actual = Map::new();
    actual.insert("steps".into(), Value::Array(steps));
    let actual = Value::Object(actual);

    let expected_path = path.with_extension("expected.json");
    let Ok(expected_text) = fs::read_to_string(&expected_path) else {
        return bless(&expected_path, &scenario.name, actual);
    };
    let mut expected: Value = serde_json::from_str(&expected_text).expect("parse expected");
    let map = expected.as_object_mut().expect("expected is an object");
    map.remove("schema_version");
    map.remove("scenario");
    if actual == expected {
        Ok(())
    } else {
        Err(format!(
            "lifecycle scenario {}:\n  actual   = {actual}\n  expected = {expected}",
            scenario.name
        ))
    }
}

/// Writes a new scenario's snapshot when `NOCTURNE_CORPUS_BLESS=1`, in the
/// committed files' shape (`schema_version` and `scenario` first).
fn bless(expected_path: &Path, name: &str, actual: Value) -> Result<(), String> {
    if std::env::var("NOCTURNE_CORPUS_BLESS").as_deref() != Ok("1") {
        return Err(format!(
            "{} is missing: run with NOCTURNE_CORPUS_BLESS=1 to write it from the engine, then review it",
            expected_path.display()
        ));
    }
    let mut snapshot = Map::new();
    snapshot.insert("schema_version".to_owned(), Value::from(1));
    snapshot.insert("scenario".to_owned(), Value::from(name));
    if let Value::Object(fields) = actual {
        snapshot.extend(fields);
    }
    let text =
        serde_json::to_string_pretty(&Value::Object(snapshot)).expect("serialise snapshot") + "\n";
    fs::write(expected_path, text)
        .unwrap_or_else(|e| panic!("write {}: {e}", expected_path.display()));
    Ok(())
}

#[test]
fn lifecycle_corpus_parity() {
    let mut paths: Vec<PathBuf> = fs::read_dir(lifecycle_corpus_dir())
        .expect("read lifecycle corpus dir")
        .map(|e| e.expect("dir entry").path())
        .filter(|p| {
            p.extension().is_some_and(|ext| ext == "json")
                && !p.to_string_lossy().ends_with(".expected.json")
        })
        .collect();
    paths.sort();
    assert!(
        paths.len() >= 20,
        "expected >= 20 lifecycle scenarios, found {}: path bug?",
        paths.len()
    );

    let failures: Vec<String> = paths.iter().filter_map(|p| run(p).err()).collect();
    assert!(
        failures.is_empty(),
        "{} of {} lifecycle scenarios differ:\n{}",
        failures.len(),
        paths.len(),
        failures.join("\n")
    );
}
