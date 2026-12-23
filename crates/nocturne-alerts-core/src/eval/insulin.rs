//! Insulin/treatment leaves: iob, cob, reservoir, temp_basal.

use rust_decimal::Decimal;

use super::{Env, Held, unknown_by};
use crate::enums::{CmpOp, TempBasalMetric, holds};
use crate::facts::ContextFact;
use crate::model::{ComparePayload, TempBasalPayload};
use crate::truth::Truth;
use crate::unknown::{UnknownFacts, UnknownReason};

pub(super) fn iob(p: &ComparePayload, env: &Env) -> Held {
    unknown_by(
        holds(p.operator, env.ctx.iob_units, env.limit(p)),
        ContextFact::Insulin,
        UnknownReason::Absent,
    )
}

pub(super) fn cob(p: &ComparePayload, env: &Env) -> Held {
    unknown_by(
        holds(p.operator, env.ctx.cob_grams, env.limit(p)),
        ContextFact::Carbs,
        UnknownReason::Absent,
    )
}

/// A bound reading is decided only where every amount it allows gives the same answer, else
/// unknown. A lower bound ("50+", at least that much) allows every amount from the bound up. An
/// upper bound (an estimate that left basal uncounted, at most that much) allows every amount from
/// the floor the host sent, or zero when it sent none, up to the bound; a floor without the upper
/// bound is ignored. The lower bound outranks the upper bound.
pub(super) fn reservoir(p: &ComparePayload, env: &Env) -> Held {
    let Some(bound) = env.ctx.reservoir_units else {
        return Held::unknown(ContextFact::Pump, UnknownReason::Absent);
    };
    let limit = env.limit(p);
    let ctx = env.ctx;
    let range = if ctx.reservoir_is_lower_bound {
        (bound, None)
    } else if ctx.reservoir_is_upper_bound {
        let floor = ctx.reservoir_floor.unwrap_or(Decimal::ZERO);
        (floor.max(Decimal::ZERO).min(bound), Some(bound))
    } else {
        return Truth::from(p.operator.apply(bound, limit)).into();
    };
    unknown_by(
        Truth::of(over_range(p.operator, range, limit)),
        ContextFact::Pump,
        UnknownReason::Inexact,
    )
}

/// The answer every amount in `[lo, hi]` gives (`hi` open when absent), or none when they differ.
fn over_range(op: CmpOp, (lo, hi): (Decimal, Option<Decimal>), limit: Decimal) -> Option<bool> {
    let hi_below = |gap: fn(Decimal, Decimal) -> bool| hi.is_some_and(|hi| gap(hi, limit));
    match op {
        CmpOp::Lt if hi_below(|hi, l| hi < l) => Some(true),
        CmpOp::Lt if lo >= limit => Some(false),
        CmpOp::Le if hi_below(|hi, l| hi <= l) => Some(true),
        CmpOp::Le if lo > limit => Some(false),
        CmpOp::Gt if lo > limit => Some(true),
        CmpOp::Gt if hi_below(|hi, l| hi <= l) => Some(false),
        CmpOp::Ge if lo >= limit => Some(true),
        CmpOp::Ge if hi_below(|hi, l| hi < l) => Some(false),
        CmpOp::Eq if hi == Some(lo) && lo == limit => Some(true),
        CmpOp::Eq if lo > limit || hi_below(|hi, l| hi < l) => Some(false),
        _ => None,
    }
}

/// No `has_ever_*` guard: no active temp is false, since the condition only
/// concerns active temps, unless the host says it does not know what runs,
/// which is unknown for either metric. `rate` compares U/hr; `percent_of_scheduled`
/// compares `rate / scheduled_rate * 100` in decimal, unknown when the
/// scheduled rate is null or zero or the percentage overflows. A temp's rate
/// stands for the whole temp, so `rate` has held since it started; the
/// scheduled rate follows the schedule within it, so `percent_of_scheduled`
/// knows no start.
pub(super) fn temp_basal(p: &TempBasalPayload, env: &Env) -> Held {
    let Some(temp) = &env.ctx.active_temp_basal else {
        return if env.ctx.active_temp_basal_unknown {
            Held::unknown(ContextFact::Insulin, UnknownReason::Absent)
        } else {
            Truth::False.into()
        };
    };
    let actual = match p.metric {
        TempBasalMetric::Rate => Some(temp.rate),
        TempBasalMetric::PercentOfScheduled => temp
            .scheduled_rate
            .and_then(|scheduled| temp.rate.checked_div(scheduled))
            .and_then(|ratio| ratio.checked_mul(Decimal::ONE_HUNDRED)),
    };
    let since = (p.metric == TempBasalMetric::Rate).then_some(temp.started_at);
    Held::since(holds(p.operator, actual, env.limit(p)), since).because(UnknownFacts::of(
        ContextFact::Insulin,
        UnknownReason::Absent,
    ))
}
