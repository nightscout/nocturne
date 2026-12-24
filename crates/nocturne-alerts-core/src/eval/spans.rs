//! State-span and cross-alert leaves: alert_state, override_active,
//! do_not_disturb, pump_state, state_span_active, sleep_session_active,
//! sensor_state.

use chrono::{DateTime, Utc};

use super::elapsed::{ClockLeaf, Elapsed, active_for};
use super::{Env, Held};
use crate::clock_anomaly::ClockAnchor;
use crate::context::{SensorContext, StartedSpan};
use crate::enums::{AlertStateKind, SensorState};
use crate::facts::ContextFact;
use crate::model::{
    ActiveForPayload, AlertStatePayload, PumpStatePayload, SensorStatePayload, SleepSessionPayload,
    StateSpanPayload,
};
use crate::truth::Truth;
use crate::unknown::UnknownReason;

/// Cross-alert state. `firing`: the snapshot's state is "firing" (ASCII case
/// ignored); `delivered`: firing, and it reached somebody outside the app;
/// `unacknowledged`: firing and not acknowledged; `acknowledged`: acknowledged
/// whatever the state. `for_minutes` holds from the first delivery for
/// `delivered`, from the acknowledgement for `acknowledged`, from the end of
/// the last one, if a long gap ended one, for `unacknowledged`, and from the
/// trigger otherwise. No snapshot is false, the other alert not firing, unless
/// the host could not read the alerts.
pub(super) fn alert_state(p: &AlertStatePayload, ctx: &SensorContext) -> ClockLeaf {
    let Some(snapshot) = ctx.active_alerts.get(&p.alert_id) else {
        return absent_unless_unread(ctx.active_alerts_unknown, ContextFact::ActiveAlerts);
    };
    let firing = snapshot.state.eq_ignore_ascii_case("firing");
    let anchor = match p.state {
        AlertStateKind::Firing if firing => Some(snapshot.triggered_at),
        AlertStateKind::Delivered if firing => snapshot.delivered_at,
        AlertStateKind::Unacknowledged if firing && snapshot.acknowledged_at.is_none() => Some(
            snapshot
                .unacknowledged_since
                .unwrap_or(snapshot.triggered_at),
        ),
        AlertStateKind::Acknowledged => snapshot.acknowledged_at,
        AlertStateKind::Firing | AlertStateKind::Delivered | AlertStateKind::Unacknowledged => None,
    };
    match (anchor, p.for_minutes) {
        (None, _) => ClockLeaf::Fixed(Truth::False),
        (Some(_), None) => ClockLeaf::Fixed(Truth::True),
        (Some(at), Some(m)) => {
            ClockLeaf::Measured(Elapsed::held_for(at, m, ClockAnchor::ActiveAlerts))
        }
    }
}

/// The answer of a missing entry that says "none": false, or unknown by `fact`
/// when the host could not read it.
pub(super) fn absent_unless_unread(unread: bool, fact: ContextFact) -> ClockLeaf {
    if unread {
        ClockLeaf::Unknown(fact, UnknownReason::Absent)
    } else {
        ClockLeaf::Fixed(Truth::False)
    }
}

/// A span whose absence is an answer, "not active", unless the host could not
/// read it: absent and `unread` is unknown by `fact`, whatever `is_active`.
pub(super) fn active_unless_unread(
    p: &ActiveForPayload,
    active: Option<StartedSpan>,
    unread: bool,
    fact: ContextFact,
    source: ClockAnchor,
) -> ClockLeaf {
    if active.is_none() && unread {
        return ClockLeaf::Unknown(fact, UnknownReason::Absent);
    }
    active_for(
        p.is_active,
        p.for_minutes,
        active.map(|s| s.started_at),
        source,
    )
}

/// No `has_ever_*` guard: no override is the legitimate "no override" state.
pub(super) fn override_active(p: &ActiveForPayload, ctx: &SensorContext) -> ClockLeaf {
    active_unless_unread(
        p,
        ctx.active_override,
        ctx.active_override_unknown,
        ContextFact::StateSpans,
        ClockAnchor::ActiveOverride,
    )
}

/// A null snapshot means DND is off, unless the host could not read it.
pub(super) fn do_not_disturb(p: &ActiveForPayload, ctx: &SensorContext) -> ClockLeaf {
    active_unless_unread(
        p,
        ctx.active_do_not_disturb,
        ctx.active_do_not_disturb_unknown,
        ContextFact::DoNotDisturb,
        ClockAnchor::ActiveDoNotDisturb,
    )
}

/// Reads the entry for the mode it names: the latest start when the mode is
/// repeated, so a repeat never makes `for_minutes` hold sooner. `is_active:
/// false` is true whenever that mode is not active, including when no mode is.
/// With the named mode absent, an active mode the crate cannot name may or may
/// not be it: unknown wherever the answer depends on it, and with `is_active:
/// true` and `for_minutes` false until the earliest such span has lasted that
/// long. With the named mode absent and the modes unread it is unknown.
pub(super) fn pump_state(p: &PumpStatePayload, ctx: &SensorContext) -> ClockLeaf {
    let named = ctx
        .active_pump_modes
        .iter()
        .filter(|m| m.mode == Some(p.mode))
        .map(|m| m.started_at)
        .max();
    let unrecognised = ctx
        .active_pump_modes
        .iter()
        .filter(|m| m.mode.is_none())
        .map(|m| m.started_at)
        .min();
    if named.is_none() && ctx.active_pump_modes_unknown {
        return ClockLeaf::Unknown(ContextFact::StateSpans, UnknownReason::Absent);
    }
    match (named, unrecognised, p.for_minutes) {
        (None, Some(started_at), Some(m)) if p.is_active => ClockLeaf::UnknownOnceHeld(
            Elapsed::held_for(started_at, m, ClockAnchor::ActivePumpModes),
        ),
        (None, Some(_), _) => {
            ClockLeaf::Unknown(ContextFact::StateSpans, UnknownReason::Unrecognised)
        }
        _ => active_for(
            p.is_active,
            p.for_minutes,
            named,
            ClockAnchor::ActivePumpModes,
        ),
    }
}

/// Generic state-span leaf. The lookup key is the exact `(category, state)`
/// pair; a null state means "any state of this category". A span of a
/// category the crate cannot name is not in the map, and cannot be the
/// category the leaf names. A key the host could not read, or whose span
/// is past its longest run, is unknown.
pub(super) fn state_span_active(p: &StateSpanPayload, ctx: &SensorContext) -> ClockLeaf {
    let span = ctx.active_state_spans.get(&(p.category, p.state.clone()));
    if span.is_none() && ctx.state_span_unknown(p.category, p.state.as_deref()) {
        return ClockLeaf::Unknown(ContextFact::StateSpans, UnknownReason::Absent);
    }
    active_for(
        p.is_active,
        p.for_minutes,
        span.map(|s| s.started_at),
        ClockAnchor::ActiveStateSpans,
    )
}

/// `is_active` true fires while a sleep session is active, false while none
/// is; with none and the sessions unread it is unknown.
pub(super) fn sleep_session_active(p: &SleepSessionPayload, env: &Env) -> Held {
    if env.ctx.sleep_session_unknown && !env.ctx.sleep_session_active {
        return Held::unknown(ContextFact::Sleep, UnknownReason::Absent);
    }
    Truth::from(env.ctx.sleep_session_active == p.is_active).into()
}

/// The sensor's state at `now` is one of `states`. With no state, a context
/// whose newest reading has a value says only that it is not `no_value`: a
/// leaf that lists nothing else is false, any other is unknown, since a state
/// no source reported may still hold. With no state and no value it is
/// unknown. A name this crate cannot name may be any state, the leaf's or
/// another, so it is unknown too. `for_minutes` holds from the state's start,
/// and with no start known it is unknown.
pub(super) fn sensor_state(
    p: &SensorStatePayload,
    ctx: &SensorContext,
    now: DateTime<Utc>,
) -> ClockLeaf {
    let Some(snapshot) = ctx.sensor_state_at(now) else {
        return if ctx.latest_value.is_some() && p.states.iter().all(|&s| s == SensorState::NoValue)
        {
            ClockLeaf::Fixed(Truth::False)
        } else {
            ClockLeaf::Unknown(ContextFact::SensorState, UnknownReason::Absent)
        };
    };
    let Some(state) = snapshot.state else {
        return ClockLeaf::Unknown(ContextFact::SensorState, UnknownReason::Unrecognised);
    };
    if !p.states.contains(&state) {
        return ClockLeaf::Fixed(Truth::False);
    }
    match (snapshot.since, p.for_minutes) {
        (Some(at), None) => ClockLeaf::Began(at),
        (None, None) => ClockLeaf::Fixed(Truth::True),
        (Some(at), Some(m)) => {
            ClockLeaf::Measured(Elapsed::held_for(at, m, ClockAnchor::SensorState))
        }
        (None, Some(_)) => ClockLeaf::Unknown(ContextFact::SensorState, UnknownReason::Absent),
    }
}
