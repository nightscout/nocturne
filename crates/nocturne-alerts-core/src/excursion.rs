//! The excursion state machine, idle → active → hysteresis
//! (engine-semantics.md §6). Hysteresis expires against the instant the
//! excursion entered it, persisted as `hysteresis_started_at`.

use std::collections::HashMap;

use chrono::{DateTime, TimeDelta, Utc};
use serde_json::{Map, Value};
use uuid::Uuid;

use crate::clock_anomaly::ClockAnchor;
use crate::eval::elapsed::{Elapsed, Measure};
use crate::lifecycle::{self, ActOutcome, Action, GapOutcome, Lifecycle, Open, Renotification};
use crate::long_gap::{Arrival, Judged};
use crate::renotify::Renotify;
use crate::supersession::Supersession;
use crate::through_doubt::{Rest, ThroughDoubt};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub enum TrackerStateKind {
    Idle,
    Active,
    Hysteresis,
}

impl TrackerStateKind {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            TrackerStateKind::Idle => "idle",
            TrackerStateKind::Active => "active",
            TrackerStateKind::Hysteresis => "hysteresis",
        }
    }

    #[must_use]
    pub fn from_wire(s: &str) -> Option<Self> {
        match s {
            "idle" => Some(TrackerStateKind::Idle),
            "active" => Some(TrackerStateKind::Active),
            "hysteresis" => Some(TrackerStateKind::Hysteresis),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub enum TransitionType {
    None,
    ExcursionOpened,
    ExcursionContinues,
    HysteresisStarted,
    HysteresisResumed,
    ExcursionClosed,
}

impl TransitionType {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            TransitionType::None => "none",
            TransitionType::ExcursionOpened => "opened",
            TransitionType::ExcursionContinues => "continues",
            TransitionType::HysteresisStarted => "hysteresis_started",
            TransitionType::HysteresisResumed => "hysteresis_resumed",
            TransitionType::ExcursionClosed => "closed",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub enum CloseReason {
    Hysteresis,
    AutoResolve,
    Manual,
    RuleDisabled,
    /// A hysteresis that the hold bound began closed (engine-semantics.md
    /// §6.4): the root had been unknown for [`HOLD_BOUND`].
    HoldBound,
}

impl CloseReason {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            CloseReason::Hysteresis => "hysteresis",
            CloseReason::AutoResolve => "auto",
            CloseReason::Manual => "manual",
            CloseReason::RuleDisabled => "rule-disabled",
            CloseReason::HoldBound => "hold-bound",
        }
    }

    #[must_use]
    pub fn from_wire(s: &str) -> Option<Self> {
        match s {
            "hysteresis" => Some(CloseReason::Hysteresis),
            "auto" => Some(CloseReason::AutoResolve),
            "manual" => Some(CloseReason::Manual),
            "rule-disabled" => Some(CloseReason::RuleDisabled),
            "hold-bound" => Some(CloseReason::HoldBound),
            _ => None,
        }
    }
}

/// How long a rule may hold (engine-semantics.md §6.4) before its hold is
/// reported, and an excursion it holds open reads its root as not met.
pub const HOLD_BOUND: TimeDelta = TimeDelta::hours(24);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[must_use]
pub struct Transition {
    pub kind: TransitionType,
    /// The excursion involved, as its rule's 1-based ordinal for it.
    pub excursion: Option<u32>,
    pub close_reason: Option<CloseReason>,
    /// An opening while the rule is silent (engine-semantics.md §6.5.6),
    /// which is settled without sending.
    pub silent: bool,
    /// A doubt alone opened it with the answer the last one had
    /// (engine-semantics.md §6.6), so it is settled without sending.
    pub answer_kept: bool,
}

impl Transition {
    fn none() -> Self {
        Transition {
            kind: TransitionType::None,
            excursion: None,
            close_reason: None,
            silent: false,
            answer_kept: false,
        }
    }

    /// `{type, excursion_ordinal?, close_reason?, silent?,
    /// answer_kept?}`; the ordinal names
    /// the excursion the transition involved, which a close has already
    /// cleared from the state.
    #[must_use]
    pub fn to_json(self) -> Value {
        let mut o = Map::new();
        o.insert("type".into(), self.kind.wire().into());
        if let Some(excursion) = self.excursion {
            o.insert("excursion_ordinal".into(), excursion.into());
        }
        if let Some(reason) = self.close_reason {
            o.insert("close_reason".into(), reason.wire().into());
        }
        if self.silent {
            o.insert("silent".into(), true.into());
        }
        if self.answer_kept {
            o.insert("answer_kept".into(), true.into());
        }
        Value::Object(o)
    }
}

/// Per-rule persisted tracker state.
#[derive(Debug, Clone, Copy)]
pub struct TrackerState {
    pub state: TrackerStateKind,
    /// The active excursion's ordinal.
    pub active_excursion: Option<u32>,
    /// The ordinal of the excursion the rule opened last, 0 before its first.
    /// A rule numbers its excursions 1, 2, ... in the order it opens them, so
    /// an excursion is identified by its rule and this ordinal
    /// (engine-semantics.md §7).
    pub last_excursion: u32,
    pub updated_at: DateTime<Utc>,
    /// When the active excursion entered hysteresis; set only in
    /// [`TrackerStateKind::Hysteresis`].
    pub hysteresis_started_at: Option<DateTime<Utc>>,
    /// Idle after an auto-resolve closed an excursion whose condition still
    /// held: the rule opens nothing until an evaluation finds its condition or
    /// its auto-resolve tree false (engine-semantics.md §6.3).
    pub awaiting_rearm: bool,
    /// When the current hold began (engine-semantics.md §6.4): the first of
    /// an unbroken run of held evaluations. Cleared by any evaluation whose
    /// root is known or read as known.
    pub held_since: Option<DateTime<Utc>>,
    /// The open excursion's acknowledgement and snooze (engine-semantics.md
    /// §6.5); empty while no excursion is open.
    pub lifecycle: Lifecycle,
    /// Whether an answer can outlast a temporary basal (engine-semantics.md
    /// §6.6); `None` for a rule that does not leave a doubt aside.
    pub through_doubt: Option<ThroughDoubt>,
}

impl TrackerState {
    /// What a rule never evaluated before holds after its first held
    /// evaluation, at `now`.
    fn held_from(now: DateTime<Utc>) -> Self {
        TrackerState {
            held_since: Some(now),
            ..Self::fresh(now)
        }
    }

    fn fresh(now: DateTime<Utc>) -> Self {
        TrackerState {
            state: TrackerStateKind::Idle,
            active_excursion: None,
            last_excursion: 0,
            updated_at: now,
            hysteresis_started_at: None,
            awaiting_rearm: false,
            held_since: None,
            lifecycle: Lifecycle::default(),
            through_doubt: None,
        }
    }

    /// Whether the state records nothing but a hold, so every evaluation of
    /// the rule may have been held: idle, no excursion, not awaiting re-arm.
    #[must_use]
    pub fn holds_only_a_hold(&self) -> bool {
        self.held_since.is_some()
            && self.state == TrackerStateKind::Idle
            && self.active_excursion.is_none()
            && self.last_excursion == 0
            && !self.awaiting_rearm
    }

    /// The hold's bound as an elapsed time since it began; `None` when the
    /// rule is not held.
    pub(crate) fn hold_bound(&self) -> Option<Elapsed> {
        self.held_since.map(|since| Elapsed {
            anchor: since,
            source: Some(ClockAnchor::HeldSince),
            measure: Measure::at_least(HOLD_BOUND),
        })
    }

    /// The last decision's instant and how far ahead of `now` it is, when
    /// beyond the tolerance (engine-semantics.md §5.4): a held evaluation
    /// reads it to tell whether the hold is continuous.
    pub(crate) fn updated_ahead(&self, now: DateTime<Utc>) -> Option<(ClockAnchor, TimeDelta)> {
        Elapsed {
            anchor: self.updated_at,
            source: Some(ClockAnchor::UpdatedAt),
            measure: Measure::at_least(TimeDelta::zero()),
        }
        .ahead(now)
    }

    /// A stored hold this engine cannot have written (engine-semantics.md
    /// §6.4): while held, `updated_at` stays at or before `held_since` until
    /// the evaluation that reaches the bound sets it past the bound, and from
    /// then on the state is never active, since only a known root, which ends
    /// the hold, makes it active again. A later `updated_at` before the bound,
    /// or an active state past it, was written by an engine that does not
    /// record holds, after the hold began, so the hold is not continuous.
    fn hold_is_stale(&self) -> bool {
        let Some(since) = self.held_since else {
            return false;
        };
        let Some(bound) = since.checked_add_signed(HOLD_BOUND) else {
            return false;
        };
        (self.updated_at > since && self.updated_at < bound)
            || (self.updated_at >= bound && self.state == TrackerStateKind::Active)
    }

    /// Held, and the evaluation that reaches the bound is still to come.
    #[must_use]
    pub fn hold_pending(&self) -> bool {
        self.held_since.is_some() && !self.hold_bound_reported()
    }

    /// Where a pending hold reaches its bound.
    #[must_use]
    pub fn hold_bound_at(&self) -> Option<DateTime<Utc>> {
        self.held_since
            .filter(|_| self.hold_pending())
            .and_then(|since| since.checked_add_signed(HOLD_BOUND))
    }

    /// Whether the evaluation that reached the hold's bound was made: it sets
    /// `updated_at`, which no held evaluation before the bound moves.
    pub(crate) fn hold_bound_reported(&self) -> bool {
        self.held_since
            .and_then(|since| since.checked_add_signed(HOLD_BOUND))
            .is_some_and(|bound| self.updated_at >= bound)
    }

    /// What a stored tracker whose state string names no state is read as
    /// (engine-semantics.md §6): active while it holds an excursion, so that
    /// excursion goes on to close, otherwise idle, so the rule can fire.
    /// Hysteresis and re-arm start over.
    #[must_use]
    pub fn recovered(
        active_excursion: Option<u32>,
        last_excursion: u32,
        updated_at: DateTime<Utc>,
    ) -> Self {
        TrackerState {
            state: if active_excursion.is_some() {
                TrackerStateKind::Active
            } else {
                TrackerStateKind::Idle
            },
            active_excursion,
            last_excursion,
            updated_at,
            hysteresis_started_at: None,
            awaiting_rearm: false,
            held_since: None,
            lifecycle: Lifecycle::default(),
            through_doubt: None,
        }
    }

    /// Where the open excursion stands; `None` with no excursion open.
    fn open(&self) -> Option<Open> {
        self.active_excursion?;
        match self.state {
            TrackerStateKind::Active => Some(Open::Active),
            TrackerStateKind::Hysteresis => Some(Open::Hysteresis),
            TrackerStateKind::Idle => None,
        }
    }

    /// `updated_at = now`, except while held: then only the evaluation that
    /// reaches the bound moves it ([`TrackerState::hold_bound_reported`]).
    fn touch(&mut self, now: DateTime<Utc>) {
        if self.held_since.is_none() {
            self.updated_at = now;
        }
    }
}

/// What a held evaluation did (engine-semantics.md §6.4).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[must_use]
pub struct HeldOutcome {
    pub transition: Transition,
    /// This evaluation reached the hold's bound: once per hold.
    pub held_too_long: bool,
}

/// In-memory tracker for a set of rules. Each rule numbers its own
/// excursions ([`TrackerState::last_excursion`]).
#[derive(Debug, Default)]
pub struct ExcursionTracker {
    states: HashMap<Uuid, TrackerState>,
}

impl ExcursionTracker {
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    #[must_use]
    pub fn state(&self, rule_id: Uuid) -> Option<&TrackerState> {
        self.states.get(&rule_id)
    }

    /// Restores persisted per-rule state. State in hysteresis with no
    /// `hysteresis_started_at` adopts its `updated_at` as the start. A last
    /// ordinal below the active one is raised to it, so the next excursion
    /// never reuses the active one's ordinal. A lifecycle is kept only while
    /// an excursion is open.
    pub fn restore_state(&mut self, rule_id: Uuid, mut state: TrackerState) {
        if state.state == TrackerStateKind::Hysteresis && state.hysteresis_started_at.is_none() {
            state.hysteresis_started_at = Some(state.updated_at);
        }
        if state.open().is_none() {
            state.lifecycle = Lifecycle::default();
        }
        let is_open = state.active_excursion.is_some();
        state.through_doubt = state
            .through_doubt
            .filter(|record| record.answer.is_some() != is_open);
        state.last_excursion = state
            .last_excursion
            .max(state.active_excursion.unwrap_or(0));
        self.states.insert(rule_id, state);
    }

    /// The excursion's ordinal while it is active or in hysteresis.
    #[must_use]
    pub fn active_excursion_id(&self, rule_id: Uuid) -> Option<u32> {
        let state = self.states.get(&rule_id)?;
        match state.state {
            TrackerStateKind::Active | TrackerStateKind::Hysteresis => state.active_excursion,
            _ => None,
        }
    }

    /// Whether the rule's excursion is open (engine-semantics.md §3, clear
    /// margin): it has one that is active or in hysteresis.
    #[must_use]
    pub fn excursion_open(&self, rule_id: Uuid) -> bool {
        self.active_excursion_id(rule_id).is_some()
    }

    /// Whether the rule is idle awaiting re-arm (§6.3), so its evaluation
    /// reads the auto-resolve tree before the tracker.
    #[must_use]
    pub fn awaiting_rearm(&self, rule_id: Uuid) -> bool {
        self.states
            .get(&rule_id)
            .is_some_and(|s| s.state == TrackerStateKind::Idle && s.awaiting_rearm)
    }

    /// Advances the rule's state for one evaluation; `updated_at` becomes
    /// `now` whatever the transition. `auto_resolve_met` is the rule's
    /// auto-resolve tree this evaluation, read only while the rule awaits
    /// re-arm (§6.3); a rule without one passes false.
    /// The root is known, or read as known: the hold, if any, is over. With no
    /// rule to check it, [`TrackerState::through_doubt`] is dropped.
    pub fn process_evaluation(
        &mut self,
        rule_id: Uuid,
        condition_met: bool,
        auto_resolve_met: bool,
        now: DateTime<Utc>,
    ) -> Transition {
        if let Some(state) = self.states.get_mut(&rule_id) {
            state.through_doubt = None;
        }
        self.advance(rule_id, condition_met, auto_resolve_met, now)
    }

    /// [`ExcursionTracker::process_evaluation`] of a rule whose
    /// `through_doubt` is checked.
    pub(crate) fn advance(
        &mut self,
        rule_id: Uuid,
        condition_met: bool,
        auto_resolve_met: bool,
        now: DateTime<Utc>,
    ) -> Transition {
        let state = self
            .states
            .entry(rule_id)
            .or_insert_with(|| TrackerState::fresh(now));
        state.held_since = None;
        advance(state, condition_met, auto_resolve_met, now)
    }

    /// An evaluation the rule holds (§6.4). The first of a hold records its
    /// start, creating the rule's state if it has none. Before the bound only
    /// an elapsed hysteresis window closes. The evaluation that reaches it is
    /// reported, once per hold, and from it an open excursion reads its root as
    /// not met, so it goes through hysteresis and closes; a rule with none is
    /// left as it is. The bound's start beyond the tolerance ahead of `now`
    /// is not reached on that evaluation (§5.4). A hold that starts while
    /// `updated_at` is ahead of `now` moves it back to `now`: left ahead, it
    /// would read as written after the hold began, and restart the hold.
    pub fn process_held(&mut self, rule_id: Uuid, now: DateTime<Utc>) -> HeldOutcome {
        let state = self
            .states
            .entry(rule_id)
            .or_insert_with(|| TrackerState::held_from(now));
        if state.hold_is_stale() {
            state.held_since = None;
        }
        if state.held_since.is_none() {
            state.held_since = Some(now);
            state.updated_at = state.updated_at.min(now);
        }
        let reached = state
            .hold_bound()
            .is_some_and(|bound| bound.truth(now).is_true());
        if !reached {
            return HeldOutcome {
                transition: self.close_elapsed_hysteresis(rule_id, now),
                held_too_long: false,
            };
        }
        let held_too_long = !state.hold_bound_reported();
        let transition = if state.active_excursion.is_some() {
            advance(state, false, false, now)
        } else {
            if held_too_long {
                state.updated_at = now;
            }
            Transition::none()
        };
        HeldOutcome {
            transition,
            held_too_long,
        }
    }

    /// Closes the rule's excursion when it is in hysteresis and the window has
    /// elapsed (§6.1), without an evaluation: a host's periodic check for
    /// windows no evaluation arrives to close. Any other state is a `None`
    /// transition and unchanged.
    pub fn close_elapsed_hysteresis(&mut self, rule_id: Uuid, now: DateTime<Utc>) -> Transition {
        let Some(state) = self.states.get_mut(&rule_id) else {
            return Transition::none();
        };
        if state.state != TrackerStateKind::Hysteresis || !hysteresis_elapsed(state, now) {
            return Transition::none();
        }
        state.touch(now);
        close_from_hysteresis(state)
    }

    /// Closes the rule's excursion, if it has one, from any state (§6.2);
    /// otherwise a `None` transition. An auto-resolve close of an active
    /// excursion leaves the rule awaiting re-arm (§6.3).
    pub fn force_close(
        &mut self,
        rule_id: Uuid,
        reason: CloseReason,
        now: DateTime<Utc>,
    ) -> Transition {
        let Some(state) = self.states.get_mut(&rule_id) else {
            return Transition::none();
        };
        state.through_doubt = None;
        let Some(excursion) = state.active_excursion else {
            return Transition::none();
        };
        state.awaiting_rearm =
            reason == CloseReason::AutoResolve && state.state == TrackerStateKind::Active;
        state.state = TrackerStateKind::Idle;
        state.active_excursion = None;
        state.hysteresis_started_at = None;
        state.lifecycle = Lifecycle::default();
        state.touch(now);
        Transition {
            kind: TransitionType::ExcursionClosed,
            excursion: Some(excursion),
            close_reason: Some(reason),
            silent: false,
            answer_kept: false,
        }
    }

    /// Applies a lifecycle action to the rule's open excursion
    /// (engine-semantics.md §6.5), reading the rule's `renotify`. Only the
    /// lifecycle changes, and the glucose the answer is to in
    /// [`TrackerState::through_doubt`]: the state machine's fields,
    /// `updated_at` among them, are left as they are. A rule with no excursion open refuses it.
    pub fn act(
        &mut self,
        rule_id: Uuid,
        action: &Action,
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> ActOutcome {
        let Some(state) = self.states.get_mut(&rule_id) else {
            return lifecycle::act(
                &mut Lifecycle::default(),
                None,
                rule_id,
                action,
                renotify,
                now,
            );
        };
        let open = state.open();
        let outcome = lifecycle::act(&mut state.lifecycle, open, rule_id, action, renotify, now);
        if matches!(outcome, ActOutcome::Acknowledged | ActOutcome::Snoozed) {
            state.through_doubt = state.through_doubt.map(|d| d.answered(now));
        }
        outcome
    }

    /// Whether an answer waits for a doubt to open the rule's next excursion
    /// (engine-semantics.md §6.6).
    pub(crate) fn keeps_answer(&self, rule_id: Uuid) -> bool {
        self.states
            .get(&rule_id)
            .and_then(|s| s.through_doubt)
            .is_some_and(|d| d.answer.is_some())
    }

    /// Checks the record of an answered excursion, open or closed, before the
    /// tracker advances (engine-semantics.md §6.6). `rest` is `None` for a rule
    /// that leaves no doubt aside, which has no record; `over` says that the
    /// auto-resolve tree found a closed one over.
    pub(crate) fn check_answer(
        &mut self,
        rule_id: Uuid,
        rest: Option<&Rest>,
        over: bool,
        arrivals: &[Arrival],
        now: DateTime<Utc>,
    ) {
        let Some(state) = self.states.get_mut(&rule_id) else {
            return;
        };
        let (Some(record), Some(rest)) = (state.through_doubt, rest) else {
            let is_answered = state.open().is_some() && state.lifecycle.is_answered();
            state.through_doubt = rest
                .filter(|_| is_answered)
                .and_then(|rest| rest.record_late(now));
            return;
        };
        state.through_doubt = match record.answer {
            None if !state.lifecycle.is_answered() => Some(record),
            None => Some(record.check(rest, &state.lifecycle, arrivals, now)),
            Some(answer) => {
                let snooze_over = answer.acknowledged_at.is_none()
                    && answer.snoozed_until.is_none_or(|until| until <= now);
                Some(record.check(rest, &answer, arrivals, now))
                    .filter(|d| d.holds() && !over && !snooze_over)
            }
        };
    }

    /// Gives an excursion that `transition` opened the answer the last one
    /// had, when a doubt alone opened it, and else none.
    pub(crate) fn keep_answer(
        &mut self,
        rule_id: Uuid,
        mut transition: Transition,
        by_doubt_alone: bool,
    ) -> Transition {
        if transition.kind != TransitionType::ExcursionOpened {
            return transition;
        }
        let Some(state) = self.states.get_mut(&rule_id) else {
            return transition;
        };
        let record = state.through_doubt.filter(|_| by_doubt_alone);
        if let Some(lifecycle) = record.and_then(|d| d.reopened()) {
            state.lifecycle = lifecycle;
            transition.answer_kept = true;
        }
        state.through_doubt = record.map(ThroughDoubt::taken);
        transition
    }

    /// Ends the answer to an open excursion whose glucose got worse, on an
    /// evaluation whose root is true or read as true.
    pub(crate) fn end_worse(
        &mut self,
        rule_id: Uuid,
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> Option<GapOutcome> {
        self.states
            .get_mut(&rule_id)
            .filter(|s| s.open().is_some() && s.lifecycle.is_answered())
            .filter(|s| s.through_doubt.is_some_and(|d| d.is_worse()))
            .map(|s| s.lifecycle.end_answer(renotify, now))
    }

    /// The record afresh, while the open excursion is unanswered.
    pub(crate) fn record_unanswered(
        &mut self,
        rule_id: Uuid,
        rest: &Rest,
        arrivals: &[Arrival],
        now: DateTime<Utc>,
    ) {
        if let Some(state) = self
            .states
            .get_mut(&rule_id)
            .filter(|s| s.open().is_some() && !s.lifecycle.is_answered())
        {
            state.through_doubt = rest.record(state.through_doubt, arrivals, now);
        }
    }

    /// Starts the repeat clock of an excursion `transition` opened, unless it
    /// opened silent: the opening is its first notification
    /// (engine-semantics.md §6.5.7). A rule without `renotify` has no clock.
    pub fn start_renotify_clock(
        &mut self,
        rule_id: Uuid,
        transition: Transition,
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) {
        if transition.kind != TransitionType::ExcursionOpened
            || transition.silent
            || transition.answer_kept
            || renotify.is_none()
        {
            return;
        }
        if let Some(state) = self.states.get_mut(&rule_id) {
            state.lifecycle.renotify_from = Some(now);
        }
    }

    /// Where the rule's hold began, unless it is one this engine cannot have
    /// written ([`TrackerState::hold_is_stale`]).
    pub(crate) fn hold_start(&self, rule_id: Uuid) -> Option<DateTime<Utc>> {
        self.states
            .get(&rule_id)
            .filter(|s| !s.hold_is_stale())
            .and_then(|s| s.held_since)
    }

    /// The gap check of an evaluation that knew its root
    /// (engine-semantics.md §6.5.8); nothing without an excursion open.
    pub(crate) fn judge(
        &mut self,
        rule_id: Uuid,
        met: bool,
        judged: Judged,
        arrivals: &[Arrival],
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> GapOutcome {
        self.states
            .get_mut(&rule_id)
            .filter(|s| s.open().is_some())
            .map_or_else(GapOutcome::default, |s| {
                s.lifecycle.judge(met, judged, arrivals, renotify, now)
            })
    }

    /// The interval repeat of the rule's open excursion due at `now`, if one
    /// is (engine-semantics.md §6.5.7).
    pub fn repeat(
        &mut self,
        rule_id: Uuid,
        renotify: &Renotify,
        now: DateTime<Utc>,
    ) -> Option<Renotification> {
        let state = self.states.get_mut(&rule_id)?;
        let open = state.open()?;
        state.lifecycle.repeat(open, renotify, now)
    }

    /// Where the rule's next interval repeat falls while one can.
    #[must_use]
    pub fn repeat_due_at(&self, rule_id: Uuid, renotify: &Renotify) -> Option<DateTime<Utc>> {
        let state = self.states.get(&rule_id)?;
        state.lifecycle.repeat_due_at(state.open()?, renotify)
    }

    /// Marks `transition` silent when it opened the rule's excursion while
    /// `supersession` silences the rule, and starts that excursion's
    /// lifecycle silenced from `now` (engine-semantics.md §6.5.6).
    pub fn silence_opening(
        &mut self,
        rule_id: Uuid,
        mut transition: Transition,
        supersession: &Supersession,
        now: DateTime<Utc>,
    ) -> Transition {
        if transition.kind != TransitionType::ExcursionOpened || !supersession.silent(rule_id) {
            return transition;
        }
        if let Some(state) = self.states.get_mut(&rule_id) {
            state.lifecycle.silenced_since = Some(now);
            transition.silent = true;
        }
        transition
    }
}

/// One evaluation's step of the state machine; `updated_at` becomes `now`
/// whatever the transition.
fn advance(
    state: &mut TrackerState,
    condition_met: bool,
    auto_resolve_met: bool,
    now: DateTime<Utc>,
) -> Transition {
    let transition = match state.state {
        TrackerStateKind::Idle => handle_idle(state, condition_met, auto_resolve_met),
        TrackerStateKind::Active => handle_active(state, condition_met, now),
        TrackerStateKind::Hysteresis => handle_hysteresis(state, condition_met, now),
    };
    state.updated_at = now;
    transition
}

fn handle_idle(
    state: &mut TrackerState,
    condition_met: bool,
    auto_resolve_met: bool,
) -> Transition {
    if state.awaiting_rearm {
        if condition_met && auto_resolve_met {
            return Transition::none();
        }
        state.awaiting_rearm = false;
    }
    if !condition_met {
        return Transition::none();
    }
    open_excursion(state)
}

fn open_excursion(state: &mut TrackerState) -> Transition {
    state.last_excursion = state.last_excursion.saturating_add(1);
    let ordinal = state.last_excursion;
    state.state = TrackerStateKind::Active;
    state.active_excursion = Some(ordinal);
    state.lifecycle = Lifecycle::default();
    Transition {
        kind: TransitionType::ExcursionOpened,
        excursion: Some(ordinal),
        close_reason: None,
        silent: false,
        answer_kept: false,
    }
}

fn handle_active(state: &mut TrackerState, condition_met: bool, now: DateTime<Utc>) -> Transition {
    if condition_met {
        return Transition {
            kind: TransitionType::ExcursionContinues,
            excursion: state.active_excursion,
            close_reason: None,
            silent: false,
            answer_kept: false,
        };
    }
    state.state = TrackerStateKind::Hysteresis;
    state.hysteresis_started_at = Some(now);
    Transition {
        kind: TransitionType::HysteresisStarted,
        excursion: state.active_excursion,
        close_reason: None,
        silent: false,
        answer_kept: false,
    }
}

fn handle_hysteresis(
    state: &mut TrackerState,
    condition_met: bool,
    now: DateTime<Utc>,
) -> Transition {
    if condition_met {
        state.state = TrackerStateKind::Active;
        state.hysteresis_started_at = None;
        if let Some(from) = state.lifecycle.renotify_from {
            state.lifecycle.renotify_from = Some(from.max(now));
        }
        return Transition {
            kind: TransitionType::HysteresisResumed,
            excursion: state.active_excursion,
            close_reason: None,
            silent: false,
            answer_kept: false,
        };
    }

    if hysteresis_elapsed(state, now) {
        return close_from_hysteresis(state);
    }
    Transition::none()
}

/// A hysteresis that began once the hold had lasted its bound was begun by
/// the bound, since a known root ends the hold.
fn close_from_hysteresis(state: &mut TrackerState) -> Transition {
    let excursion = state.active_excursion;
    let bound_began = state
        .held_since
        .filter(|_| !state.hold_is_stale())
        .and_then(|held| held.checked_add_signed(HOLD_BOUND))
        .zip(state.hysteresis_started_at)
        .is_some_and(|(bound, started)| started >= bound);
    let reason = if bound_began {
        CloseReason::HoldBound
    } else {
        CloseReason::Hysteresis
    };
    state.state = TrackerStateKind::Idle;
    state.active_excursion = None;
    state.hysteresis_started_at = None;
    state.awaiting_rearm = false;
    state.through_doubt = state
        .through_doubt
        .filter(|_| reason == CloseReason::Hysteresis)
        .and_then(|d| d.closed(state.lifecycle));
    state.lifecycle = Lifecycle::default();
    Transition {
        kind: TransitionType::ExcursionClosed,
        excursion,
        close_reason: Some(reason),
        silent: false,
        answer_kept: false,
    }
}

/// `now >= hysteresis_started_at` (§6.1). Every hysteresis state has a
/// start: entering hysteresis sets one and
/// [`ExcursionTracker::restore_state`] adopts one. A start beyond the
/// tolerance ahead of `now` does not close the window (§5.4).
fn hysteresis_elapsed(state: &TrackerState, now: DateTime<Utc>) -> bool {
    hysteresis_window(state).is_some_and(|w| w.truth(now).is_true())
}

/// The window that `state` started, which has elapsed once its start is not
/// beyond the tolerance ahead (§5.4); `None` without a start.
pub(crate) fn hysteresis_window(state: &TrackerState) -> Option<Elapsed> {
    state.hysteresis_started_at.map(|started| Elapsed {
        anchor: started,
        source: Some(ClockAnchor::HysteresisStartedAt),
        measure: Measure::at_least(TimeDelta::zero()),
    })
}
