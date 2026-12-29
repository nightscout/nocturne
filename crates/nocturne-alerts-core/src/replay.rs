//! The replay driver (engine-semantics.md §8): a rule set stepped over a
//! series of pre-enriched ticks through the live driver sequence
//! ([`evaluate_parsed_rule`]), with sustained timers and the excursion
//! tracker held in memory for the call.

use std::collections::{HashMap, HashSet};

use chrono::{DateTime, Utc};
use serde::Deserialize;
use serde_json::{Map, Value, json};
use uuid::Uuid;

use crate::context::{ActiveAlertSnapshot, SensorContext};
use crate::engine::{
    EngineState, Evaluation, Rule, evaluate_parsed_rule, format_instant, met_by_json,
};
use crate::eval::MetPoint;
use crate::eval::glucose::reading_is_fresh;
use crate::excursion::{CloseReason, TrackerState, TrackerStateKind, TransitionType};
use crate::facts::{ContextFact, RuleConditions, rule_reads};
use crate::leaf_identity::collect_leaves;
use crate::model::{ConditionKind, Node, Payload};
use crate::next_change::next_change_at;
use crate::supersession::Supersession;
use crate::truth::Truth;
use crate::wall_clock::references_wall_clock;

/// How many times one rule may be stepped between two ticks, or after the last
/// tick. With every fact frozen a rule changes only where an elapsed time
/// crosses a bound, once each, or at a calendar edge, a few a day, so a
/// replay that reaches it is reported rather than cut short.
pub const MAX_STEPS_PER_GAP: usize = 1_000;

/// One replay tick: the instant and the context enriched as of it.
#[derive(Debug, Clone, Deserialize)]
pub struct ReplayTick {
    pub at: DateTime<Utc>,
    /// Its `active_alerts` are replaced by the replay's own, which are known.
    pub context: SensorContext,
    /// The rules a fire opening on this tick, or on a step before the next
    /// tick, is recorded as suppressed for by Do Not Disturb, which the host
    /// resolves.
    #[serde(default)]
    pub suppressed_rule_ids: HashSet<Uuid>,
    /// A glucose reading arrived at `at`, so every rule is evaluated, as live
    /// evaluates every rule per reading. Otherwise the tick samples the other
    /// facts between readings and evaluates only the rules a live host would
    /// evaluate then (engine-semantics.md §8).
    #[serde(default = "a_reading")]
    pub reading: bool,
}

fn a_reading() -> bool {
    true
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub enum ReplayEventKind {
    /// An excursion opened.
    Fired,
    /// An excursion opened while Do Not Disturb would have kept it silent.
    SuppressedByDnd,
    /// An excursion opened while an open rule superseded it
    /// (engine-semantics.md §6.5.6).
    Superseded,
    HysteresisStarted,
    HysteresisResumed,
    /// The excursion closed when its hysteresis window ran out.
    Closed,
    AutoResolved,
}

impl ReplayEventKind {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            ReplayEventKind::Fired => "fired",
            ReplayEventKind::SuppressedByDnd => "suppressed_by_dnd",
            ReplayEventKind::Superseded => "superseded",
            ReplayEventKind::HysteresisStarted => "hysteresis_started",
            ReplayEventKind::HysteresisResumed => "hysteresis_resumed",
            ReplayEventKind::Closed => "closed",
            ReplayEventKind::AutoResolved => "auto_resolved",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReplayEvent {
    pub at: DateTime<Utc>,
    pub rule_id: Uuid,
    pub kind: ReplayEventKind,
    /// On an opening, what the evaluation that opened it reported as met
    /// ([`Evaluation::met_by`]); empty on every other kind.
    pub met_by: Vec<(usize, ConditionKind, MetPoint)>,
}

/// A rule's state after one evaluation.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ReplayRuleState {
    pub met: Truth,
    /// An excursion is open, active or in hysteresis.
    pub firing: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReplayRuleTick {
    pub rule_id: Uuid,
    /// `None` when the body cannot be evaluated: the rule is skipped.
    pub state: Option<ReplayRuleState>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReplayTickOutcome {
    pub at: DateTime<Utc>,
    /// The rules evaluated at `at`, in evaluation order.
    pub rules: Vec<ReplayRuleTick>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LeafPoint {
    pub at: DateTime<Utc>,
    pub value: Truth,
}

/// A rule's leaf log: per leaf id, the first observation then every flip.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RuleLeafLog {
    pub rule_id: Uuid,
    pub leaves: Vec<Vec<LeafPoint>>,
}

/// A rule's node log: the points of a [`RuleLeafLog`] for every node of the
/// body, containers included, by node id (engine-semantics.md §2.2). The root,
/// node 0, is the rule's own truth.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RuleNodeLog {
    pub rule_id: Uuid,
    pub nodes: Vec<Vec<LeafPoint>>,
}

#[derive(Debug, Clone, Default)]
pub struct ReplayOptions {
    /// Report every evaluation instant and the rules evaluated there.
    pub include_ticks: bool,
    /// Report the truth of every node.
    pub include_nodes: bool,
    /// Step the rules on past the last tick up to, not including, this
    /// instant: the end of the replayed window.
    pub until: Option<DateTime<Utc>>,
    /// The rules whose alerts reach nobody outside the app, so are never
    /// `delivered` to `alert_state`. The host knows the channels.
    pub undelivered_rule_ids: HashSet<Uuid>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReplayOutcome {
    /// Rule ids in evaluation order.
    pub order: Vec<Uuid>,
    /// In the order they happened: by instant, then evaluation order.
    pub events: Vec<ReplayEvent>,
    /// In evaluation order; a rule skipped on every tick has none.
    pub leaf_transitions: Vec<RuleLeafLog>,
    /// As `leaf_transitions`; present when [`ReplayOptions::include_nodes`].
    pub node_transitions: Option<Vec<RuleNodeLog>>,
    /// Present when [`ReplayOptions::include_ticks`].
    pub ticks: Option<Vec<ReplayTickOutcome>>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
#[non_exhaustive]
pub enum ReplayError {
    DuplicateRuleId(Uuid),
    /// A rule was due more than [`MAX_STEPS_PER_GAP`] times in one gap.
    StepLimit {
        rule_id: Uuid,
        at: DateTime<Utc>,
    },
}

impl std::fmt::Display for ReplayError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            ReplayError::DuplicateRuleId(id) => write!(f, "rule id {id} appears more than once"),
            ReplayError::StepLimit { rule_id, at } => write!(
                f,
                "rule {rule_id} changes more than {MAX_STEPS_PER_GAP} times between two ticks, at {}",
                format_instant(*at)
            ),
        }
    }
}

impl std::error::Error for ReplayError {}

/// Replays `rules` over `ticks`, which are in time order. Two members of a
/// rule are not read (engine-semantics.md §8): `renotify`, since replay
/// reports no re-notification and a repeat would only add steps, and
/// `enabled_at`, which says when the rule was enabled now, not in the window.
///
/// # Errors
/// Two rules share an id, or a rule reaches [`MAX_STEPS_PER_GAP`].
pub fn replay(
    rules: &[Rule],
    ticks: impl IntoIterator<Item = ReplayTick>,
    options: ReplayOptions,
) -> Result<ReplayOutcome, ReplayError> {
    let rules: Vec<Rule> = rules
        .iter()
        .map(|r| Rule {
            renotify: None,
            enabled_at: None,
            ..r.clone()
        })
        .collect();
    let rules = rules.as_slice();
    let mut state = EngineState::new();
    state.supersession = Supersession::of(rules);
    let mut run = Run {
        rules: evaluation_order(rules)?
            .into_iter()
            .filter_map(|i| rules.get(i))
            .map(Prepared::new)
            .collect(),
        state,
        ctx: SensorContext::default(),
        suppressed: HashSet::new(),
        undelivered: options.undelivered_rule_ids,
        events: Vec::new(),
        ticks: options.include_ticks.then(Vec::new),
    };

    for tick in ticks {
        run.step_until(tick.at)?;
        let range_moved = run
            .ctx
            .target_range_holds_until
            .is_some_and(|until| until <= tick.at);
        let mut ctx = tick.context;
        ctx.active_alerts = std::mem::take(&mut run.ctx.active_alerts);
        ctx.active_alerts_unknown = false;
        if ctx.last_reading_at.is_none() && ctx.latest_timestamp.is_none() {
            ctx.last_reading_at = Some(tick.at);
        }
        run.ctx = ctx;
        run.suppressed = tick.suppressed_rule_ids;
        run.tick(tick.at, tick.reading, range_moved);
    }
    if let Some(until) = options.until {
        run.step_until(until)?;
    }

    let leaf_transitions = run
        .rules
        .iter_mut()
        .filter(|p| !p.leaf_log.is_empty())
        .map(|p| RuleLeafLog {
            rule_id: p.rule.id,
            leaves: points_of(&mut p.leaf_log),
        })
        .collect();
    let node_transitions = options.include_nodes.then(|| {
        run.rules
            .iter_mut()
            .filter(|p| !p.node_log.is_empty())
            .map(|p| RuleNodeLog {
                rule_id: p.rule.id,
                nodes: points_of(&mut p.node_log),
            })
            .collect()
    });

    Ok(ReplayOutcome {
        order: run.rules.iter().map(|p| p.rule.id).collect(),
        events: run.events,
        leaf_transitions,
        node_transitions,
        ticks: run.ticks,
    })
}

/// A rule with its body read once for the call, and how a host schedules it.
struct Prepared<'a> {
    rule: &'a Rule,
    /// `None` when it cannot be evaluated: the rule is skipped.
    body: Option<Node>,
    /// The live sweep evaluates it between readings (engine-semantics.md §5.1).
    wall_clock: bool,
    /// It reads a fact other than glucose, the time zone, the sensor's state
    /// and the target range, which a write between readings moves. The
    /// sensor's state moves with a reading, or through device-status writes
    /// that evaluate nothing; the time zone moves between readings with the
    /// clock, which evaluates nothing live.
    reads_other_facts: bool,
    /// The live sweep evaluates it where the target range can have moved
    /// (engine-semantics.md §5.1).
    reads_target_range: bool,
    reads_active_alerts: bool,
    /// When a host next has to evaluate it, or for a rule the sweep does not
    /// evaluate, close its elapsed hysteresis window.
    due: Option<DateTime<Utc>>,
    steps: usize,
    leaf_log: TruthLog,
    node_log: TruthLog,
}

impl<'a> Prepared<'a> {
    fn new(rule: &'a Rule) -> Self {
        let conditions = RuleConditions::from(rule);
        let reads = rule_reads(&conditions);
        Prepared {
            rule,
            body: rule.parse_body().ok(),
            wall_clock: references_wall_clock(&conditions),
            reads_other_facts: reads.iter().any(|f| {
                !matches!(
                    f,
                    ContextFact::Glucose
                        | ContextFact::TimeZone
                        | ContextFact::SensorState
                        | ContextFact::TargetRange
                )
            }),
            reads_target_range: reads.contains(&ContextFact::TargetRange),
            reads_active_alerts: reads.contains(&ContextFact::ActiveAlerts),
            due: None,
            steps: 0,
            leaf_log: Vec::new(),
            node_log: Vec::new(),
        }
    }
}

struct Run<'a> {
    rules: Vec<Prepared<'a>>,
    state: EngineState,
    /// The latest tick's context, holding the replay's active alerts.
    ctx: SensorContext,
    suppressed: HashSet<Uuid>,
    undelivered: HashSet<Uuid>,
    events: Vec<ReplayEvent>,
    ticks: Option<Vec<ReplayTickOutcome>>,
}

impl Run<'_> {
    /// A reading evaluates every rule. A sample is a sweep: it closes each
    /// elapsed hysteresis window, then evaluates the rules the live sweep
    /// evaluates and those reading a fact a write may have moved, or the target
    /// range where the context before this tick's no longer vouches for it
    /// (`range_moved`) and the reading is still fresh to the rule.
    fn tick(&mut self, at: DateTime<Utc>, reading: bool, range_moved: bool) {
        let mut outcomes = Vec::new();
        for i in 0..self.rules.len() {
            let Some(p) = self.rules.get_mut(i) else {
                continue;
            };
            p.steps = 0;
            let evaluated = p.wall_clock
                || p.reads_other_facts
                || (range_moved
                    && p.reads_target_range
                    && reading_is_fresh(&self.ctx, p.rule.glucose_freshness, at));
            if p.body.is_none() {
                outcomes.push(ReplayRuleTick {
                    rule_id: p.rule.id,
                    state: None,
                });
                continue;
            }
            if !reading {
                self.sweep(i, at);
            }
            if reading || evaluated {
                outcomes.extend(self.evaluate(i, at));
            }
        }
        self.record_tick(at, outcomes);
    }

    /// Steps every rule due before `limit`, each instant in turn, as the live
    /// sweep does: at an instant, a due rule has its elapsed hysteresis window
    /// closed, then a due rule the sweep evaluates is evaluated against the
    /// latest tick's context with only `now` advanced. A rule that reads the
    /// active alerts is stepped as well when a rule before it opened or closed
    /// there.
    fn step_until(&mut self, limit: DateTime<Utc>) -> Result<(), ReplayError> {
        while let Some(at) = self
            .rules
            .iter()
            .filter_map(|p| p.due)
            .filter(|&due| due < limit)
            .min()
        {
            let mut outcomes = Vec::new();
            let mut alerts_moved = false;
            for i in 0..self.rules.len() {
                let Some(p) = self.rules.get_mut(i) else {
                    continue;
                };
                let due = p.due.is_some_and(|due| due <= at);
                if !due && !(alerts_moved && p.reads_active_alerts && p.body.is_some()) {
                    continue;
                }
                p.steps = p.steps.saturating_add(1);
                if p.steps > MAX_STEPS_PER_GAP {
                    return Err(ReplayError::StepLimit {
                        rule_id: p.rule.id,
                        at,
                    });
                }
                let before = self.ctx.active_alerts.contains_key(&p.rule.id);
                let evaluated = p.wall_clock
                    || !due
                    || self
                        .state
                        .tracker
                        .state(p.rule.id)
                        .and_then(TrackerState::hold_bound_at)
                        .is_some_and(|bound| bound <= at);
                self.sweep(i, at);
                if evaluated {
                    outcomes.extend(self.evaluate(i, at));
                }
                alerts_moved |= before
                    != self
                        .rules
                        .get(i)
                        .is_some_and(|p| self.ctx.active_alerts.contains_key(&p.rule.id));
            }
            self.record_tick(at, outcomes);
        }
        Ok(())
    }

    /// One evaluation through the live driver sequence (engine-semantics.md
    /// §7) and its events.
    fn evaluate(&mut self, i: usize, at: DateTime<Utc>) -> Option<ReplayRuleTick> {
        let p = self.rules.get_mut(i)?;
        let body = p.body.as_ref()?;
        let rule = p.rule;
        let outcome = evaluate_parsed_rule(rule, body, &self.ctx, at, &mut self.state, true);
        let e = outcome.evaluation?;
        record_truths(&mut p.leaf_log, e.leaves.as_deref().unwrap_or_default(), at);
        record_truths(&mut p.node_log, &e.nodes, at);
        p.due = if p.wall_clock {
            e.next_change_at
        } else {
            sweep_due(e.tracker.as_ref(), e.next_change_at, at)
        };
        let firing = self.state.tracker.active_excursion_id(rule.id).is_some();
        self.record_evaluation(rule.id, &e, at);
        Some(ReplayRuleTick {
            rule_id: rule.id,
            state: Some(ReplayRuleState {
                met: e.root,
                firing,
            }),
        })
    }

    /// What the live sweep does to a rule it does not evaluate: close its
    /// hysteresis window once elapsed (engine-semantics.md §6.1).
    fn sweep(&mut self, i: usize, at: DateTime<Utc>) {
        let Some(p) = self.rules.get_mut(i) else {
            return;
        };
        let rule = p.rule;
        let transition = self.state.tracker.close_elapsed_hysteresis(rule.id, at);
        let tracker = self.state.tracker.state(rule.id);
        p.due = match (&p.body, tracker) {
            (Some(body), Some(s)) => sweep_due(
                Some(s),
                (s.state == TrackerStateKind::Hysteresis)
                    .then(|| next_change_at(rule, body, &self.ctx, at, &self.state, true))
                    .flatten(),
                at,
            ),
            _ => None,
        };
        if transition.kind == TransitionType::ExcursionClosed {
            self.closed(rule.id);
            self.push(at, rule.id, ReplayEventKind::Closed);
        }
    }

    fn record_evaluation(&mut self, rule_id: Uuid, e: &Evaluation, at: DateTime<Utc>) {
        match e.transition.kind {
            TransitionType::ExcursionOpened => {
                let kind = if e.transition.silent {
                    ReplayEventKind::Superseded
                } else if self.suppressed.contains(&rule_id) {
                    ReplayEventKind::SuppressedByDnd
                } else {
                    ReplayEventKind::Fired
                };
                self.state.supersession.open.insert(rule_id);
                if kind == ReplayEventKind::SuppressedByDnd {
                    self.state.supersession.muted.insert(rule_id);
                }
                self.ctx.active_alerts.insert(
                    rule_id,
                    ActiveAlertSnapshot {
                        state: "firing".to_owned(),
                        triggered_at: at,
                        acknowledged_at: None,
                        unacknowledged_since: None,
                        delivered_at: (kind == ReplayEventKind::Fired
                            && !self.undelivered.contains(&rule_id))
                        .then_some(at),
                    },
                );
                self.events.push(ReplayEvent {
                    at,
                    rule_id,
                    kind,
                    met_by: e.met_by.clone(),
                });
            }
            TransitionType::HysteresisStarted => {
                self.push(at, rule_id, ReplayEventKind::HysteresisStarted);
            }
            TransitionType::HysteresisResumed => {
                self.push(at, rule_id, ReplayEventKind::HysteresisResumed);
            }
            TransitionType::ExcursionClosed => {
                self.closed(rule_id);
                let kind = match e.transition.close_reason {
                    Some(CloseReason::AutoResolve) => ReplayEventKind::AutoResolved,
                    _ => ReplayEventKind::Closed,
                };
                self.push(at, rule_id, kind);
            }
            _ => {}
        }
        if e.auto_resolved {
            self.closed(rule_id);
            self.push(at, rule_id, ReplayEventKind::AutoResolved);
        }
    }

    fn closed(&mut self, rule_id: Uuid) {
        self.ctx.active_alerts.remove(&rule_id);
        self.state.supersession.open.remove(&rule_id);
        self.state.supersession.muted.remove(&rule_id);
    }

    fn push(&mut self, at: DateTime<Utc>, rule_id: Uuid, kind: ReplayEventKind) {
        self.events.push(ReplayEvent {
            at,
            rule_id,
            kind,
            met_by: Vec::new(),
        });
    }

    fn record_tick(&mut self, at: DateTime<Utc>, rules: Vec<ReplayRuleTick>) {
        if let Some(ticks) = &mut self.ticks
            && !rules.is_empty()
        {
            ticks.push(ReplayTickOutcome { at, rules });
        }
    }
}

/// When the sweep next acts on a rule it does not evaluate for the clock: in
/// hysteresis at `next_change_at`, which reaches the window's end no later
/// than it falls, and held where the hold reaches its bound, to evaluate it
/// there (engine-semantics.md §6.4).
fn sweep_due(
    t: Option<&TrackerState>,
    next_change_at: Option<DateTime<Utc>>,
    now: DateTime<Utc>,
) -> Option<DateTime<Utc>> {
    let t = t?;
    let window = next_change_at.filter(|_| t.state == TrackerStateKind::Hysteresis);
    let bound = t.hold_bound_at().map(|at| {
        now.checked_add_signed(crate::next_change::RESOLUTION)
            .map_or(at, |next| at.max(next))
    });
    window.into_iter().chain(bound).min()
}

/// By leaf or node id: its last value and its points.
type TruthLog = Vec<(Truth, Vec<LeafPoint>)>;

/// Turning unknown, or known again, is a flip.
fn record_truths(log: &mut TruthLog, values: &[Truth], at: DateTime<Utc>) {
    for (id, &value) in values.iter().enumerate() {
        match log.get_mut(id) {
            Some((last, points)) => {
                if *last != value {
                    *last = value;
                    points.push(LeafPoint { at, value });
                }
            }
            None => log.push((value, vec![LeafPoint { at, value }])),
        }
    }
}

fn points_of(log: &mut TruthLog) -> Vec<Vec<LeafPoint>> {
    std::mem::take(log)
        .into_iter()
        .map(|(_, points)| points)
        .collect()
}

/// Indices into `rules`, each rule after every rule it references through
/// `alert_state`, and after every rule that supersedes it where that closes no
/// cycle, so an opening at an instant is seen by the rules it silences there.
/// A supersedes edge is tried rule by rule in the given order and dropped when
/// the rule that supersedes already depends on it; a cycle of references keeps
/// the given order.
fn evaluation_order(rules: &[Rule]) -> Result<Vec<usize>, ReplayError> {
    let mut index = HashMap::with_capacity(rules.len());
    for (i, rule) in rules.iter().enumerate() {
        if index.insert(rule.id, i).is_some() {
            return Err(ReplayError::DuplicateRuleId(rule.id));
        }
    }
    let mut dependencies: Vec<Vec<usize>> = rules
        .iter()
        .map(|rule| {
            let mut deps = Vec::new();
            for id in alert_state_references(rule) {
                if let Some(&dep) = index.get(&id)
                    && !deps.contains(&dep)
                {
                    deps.push(dep);
                }
            }
            deps
        })
        .collect();
    if topological(&dependencies).is_none() {
        return Ok((0..rules.len()).collect());
    }
    for (i, rule) in rules.iter().enumerate() {
        for (higher, _) in rules
            .iter()
            .enumerate()
            .filter(|(_, r)| r.supersedes.contains(&rule.id))
        {
            if higher != i
                && !depends_on(higher, i, &dependencies)
                && let Some(deps) = dependencies.get_mut(i)
                && !deps.contains(&higher)
            {
                deps.push(higher);
            }
        }
    }
    Ok(topological(&dependencies).unwrap_or_else(|| (0..rules.len()).collect()))
}

/// Dependencies first, or none on a cycle. Depth-first on a stack of its own, so a chain of rules may
/// have any length.
fn topological(dependencies: &[Vec<usize>]) -> Option<Vec<usize>> {
    let mut visits = vec![Visit::New; dependencies.len()];
    let mut order = Vec::with_capacity(dependencies.len());
    for root in 0..dependencies.len() {
        // A rule, and the dependencies of it that are still to visit.
        let mut stack = vec![(root, None)];
        while let Some((i, pending)) = stack.pop() {
            let mut pending = match pending {
                Some(pending) => pending,
                None => match visits.get_mut(i) {
                    Some(Visit::Open) => return None,
                    Some(visit @ Visit::New) => {
                        *visit = Visit::Open;
                        dependencies.get(i).map_or(&[][..], Vec::as_slice).iter()
                    }
                    _ => continue,
                },
            };
            if let Some(&dependency) = pending.next() {
                stack.push((i, Some(pending)));
                stack.push((dependency, None));
            } else {
                if let Some(visit) = visits.get_mut(i) {
                    *visit = Visit::Done;
                }
                order.push(i);
            }
        }
    }
    Some(order)
}

/// How far [`topological`] is with a rule.
#[derive(Clone, Copy)]
enum Visit {
    New,
    Open,
    Done,
}

/// Whether `from` depends on `target`, directly or through other rules.
fn depends_on(from: usize, target: usize, dependencies: &[Vec<usize>]) -> bool {
    let mut seen = vec![false; dependencies.len()];
    let mut stack = vec![from];
    while let Some(i) = stack.pop() {
        if i == target {
            return true;
        }
        match seen.get_mut(i) {
            Some(seen) if !*seen => *seen = true,
            _ => continue,
        }
        if let Some(next) = dependencies.get(i) {
            stack.extend(next.iter().copied());
        }
    }
    false
}

/// The `alert_state` targets in the rule body, in pre-order; a body that
/// cannot be evaluated references nothing.
fn alert_state_references(rule: &Rule) -> Vec<Uuid> {
    let Ok(body) = rule.parse_body() else {
        return Vec::new();
    };
    collect_leaves(&body)
        .into_iter()
        .filter_map(|leaf| match leaf.payload() {
            Payload::AlertState(p) => Some(p.alert_id),
            _ => None,
        })
        .collect()
}

impl ReplayOutcome {
    /// The replay corpus result shape.
    #[must_use]
    pub fn to_json(&self) -> Value {
        let mut o = Map::new();
        o.insert(
            "order".into(),
            self.order.iter().map(|id| id.to_string()).collect(),
        );
        o.insert(
            "events".into(),
            self.events.iter().map(event_json).collect(),
        );
        o.insert(
            "leaf_transitions".into(),
            self.leaf_transitions
                .iter()
                .map(|log| log_json(log.rule_id, "leaves", "leaf_id", &log.leaves))
                .collect(),
        );
        if let Some(logs) = &self.node_transitions {
            o.insert(
                "node_transitions".into(),
                logs.iter()
                    .map(|log| log_json(log.rule_id, "nodes", "node_id", &log.nodes))
                    .collect(),
            );
        }
        if let Some(ticks) = &self.ticks {
            o.insert("ticks".into(), ticks.iter().map(tick_json).collect());
        }
        Value::Object(o)
    }
}

fn event_json(event: &ReplayEvent) -> Value {
    let mut o = Map::new();
    o.insert("at".into(), format_instant(event.at).into());
    o.insert("rule_id".into(), event.rule_id.to_string().into());
    o.insert("kind".into(), event.kind.wire().into());
    if !event.met_by.is_empty() {
        o.insert("met_by".into(), met_by_json(&event.met_by));
    }
    Value::Object(o)
}

fn log_json(rule_id: Uuid, entries: &str, id_field: &str, logs: &[Vec<LeafPoint>]) -> Value {
    let logs = logs.iter().enumerate().map(|(id, points)| {
        json!({
            id_field: id,
            "points": points
                .iter()
                .map(|p| {
                    let mut point = Map::new();
                    point.insert("at_ms".into(), p.at.timestamp_millis().into());
                    p.value.write(&mut point, "value");
                    Value::Object(point)
                })
                .collect::<Vec<_>>(),
        })
    });
    json!({ "rule_id": rule_id.to_string(), entries: logs.collect::<Vec<_>>() })
}

fn tick_json(tick: &ReplayTickOutcome) -> Value {
    let rules = tick.rules.iter().map(|r| match r.state {
        None => json!({ "rule_id": r.rule_id.to_string(), "skipped": true }),
        Some(s) => {
            let mut o = Map::new();
            o.insert("rule_id".into(), r.rule_id.to_string().into());
            s.met.write(&mut o, "met");
            o.insert("firing".into(), s.firing.into());
            Value::Object(o)
        }
    });
    json!({ "at": format_instant(tick.at), "rules": rules.collect::<Vec<_>>() })
}
