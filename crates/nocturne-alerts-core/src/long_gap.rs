//! A gap in what an acknowledged excursion's rule is judged on
//! (engine-semantics.md §6.5.8): what a rule is judged on, where a gap in it
//! runs from, and when one is long.

use chrono::{DateTime, TimeDelta, Utc};
use serde::Deserialize;

use crate::clock_anomaly::{ClockAnchor, since_anchor};
use crate::context::{SensorContext, check_timestamp};
use crate::enums::LimitFact;
use crate::eval::determination::usable_determination_at;
use crate::eval::glucose::{judges_freshness, usable_reading_at};
use crate::eval::judges_determination_freshness;
use crate::leaf_identity::collect_leaves;
use crate::model::{ConditionKind, Node};

/// The longest gap an acknowledgement outlasts.
pub const LONG_GAP: TimeDelta = TimeDelta::minutes(30);

/// A usable reading a host stored together with the one it judges.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(try_from = "WireArrival")]
pub struct Arrival {
    pub at: DateTime<Utc>,
    pub received_at: DateTime<Utc>,
}

#[derive(Deserialize)]
struct WireArrival {
    at: DateTime<Utc>,
    received_at: DateTime<Utc>,
}

impl TryFrom<WireArrival> for Arrival {
    type Error = String;

    fn try_from(w: WireArrival) -> Result<Self, String> {
        Ok(Arrival {
            at: check_timestamp(w.at, "arrivals.at")?,
            received_at: check_timestamp(w.received_at, "arrivals.received_at")?,
        })
    }
}

/// What one evaluation judged a rule on.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Judged {
    /// The usable reading that arrived in time, or the loop's usable
    /// determination, by its own time; `None` without one.
    At(Option<DateTime<Utc>>),
    /// Facts with no time of their own: only a hold, from its start, says
    /// that they were missing.
    Held(Option<DateTime<Utc>>),
}

impl Judged {
    /// `held_since` is the hold this evaluation ends.
    pub(crate) fn of(
        body: &Node,
        ctx: &SensorContext,
        glucose_freshness: TimeDelta,
        held_since: Option<DateTime<Utc>>,
        now: DateTime<Utc>,
    ) -> Self {
        let leaves = collect_leaves(body);
        if leaves.iter().any(|leaf| {
            judges_freshness(leaf.kind())
                || leaf.kind() == ConditionKind::Predicted
                || leaf.payload().limit_fact() == Some(LimitFact::LatestGlucose)
        }) {
            Judged::At(reading_in_time(ctx, glucose_freshness, now))
        } else if leaves
            .iter()
            .any(|leaf| judges_determination_freshness(leaf.kind()))
        {
            Judged::At(usable_determination_at(ctx, glucose_freshness, now))
        } else {
            Judged::Held(held_since)
        }
    }
}

/// The time of the usable reading, when it arrived in time.
pub(crate) fn reading_in_time(
    ctx: &SensorContext,
    glucose_freshness: TimeDelta,
    now: DateTime<Utc>,
) -> Option<DateTime<Utc>> {
    usable_reading_at(ctx, glucose_freshness, now).filter(|&at| {
        ctx.latest_received_at
            .is_none_or(|received| arrived_in_time(at, received.min(now)))
    })
}

/// Whether a reading taken at `at` shows that somebody could watch then. One
/// received more than [`LONG_GAP`] later tells what happened, not what anybody
/// saw.
fn arrived_in_time(at: DateTime<Utc>, received_at: DateTime<Utc>) -> bool {
    received_at.signed_duration_since(at) <= LONG_GAP
}

/// The stretch from the start of a gap to where it ends.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Gap {
    pub(crate) from: DateTime<Utc>,
    pub(crate) to: DateTime<Utc>,
}

impl Gap {
    /// The gap `judged` ends, from `watched_until` when the lifecycle has
    /// one. `None` when there is nothing to measure.
    pub(crate) fn of(
        judged: Judged,
        watched_until: Option<DateTime<Utc>>,
        acknowledged_at: DateTime<Utc>,
        now: DateTime<Utc>,
    ) -> Option<Self> {
        match judged {
            Judged::At(at) => at.map(|to| Gap {
                from: watched_until.unwrap_or(acknowledged_at),
                to,
            }),
            Judged::Held(since) => watched_until.or(since).map(|from| Gap { from, to: now }),
        }
    }

    /// Whether the longest stretch without a reading that counts is over
    /// [`LONG_GAP`]. A start beyond the clock tolerance ahead of `now` leaves
    /// the length unknown, which reads as long.
    pub(crate) fn is_long(self, arrivals: &[Arrival], now: DateTime<Utc>) -> bool {
        if ahead(self.from, now).is_some() {
            return true;
        }
        let mut counted: Vec<DateTime<Utc>> = arrivals
            .iter()
            .filter(|a| arrived_in_time(a.at, a.received_at))
            .map(|a| a.at)
            .filter(|&at| at > self.from && at < self.to)
            .collect();
        counted.push(self.to);
        counted.sort_unstable();
        let mut previous = self.from;
        counted.into_iter().any(|at| {
            let stretch = at.signed_duration_since(previous);
            previous = at;
            stretch > LONG_GAP
        })
    }
}

/// How far ahead of `now` a stored `watched_until` is, when beyond the
/// tolerance (engine-semantics.md §5.4).
pub(crate) fn ahead(at: DateTime<Utc>, now: DateTime<Utc>) -> Option<(ClockAnchor, TimeDelta)> {
    since_anchor(now.signed_duration_since(at))
        .err()
        .map(|by| (ClockAnchor::WatchedUntil, by))
}

/// Whether the acknowledgement is old enough for a gap to end it: one made
/// inside the gap was made knowing of it. One beyond the tolerance ahead of
/// `now` is of unknown age, which reads as old.
pub(crate) fn acknowledged_long_ago(acknowledged_at: DateTime<Utc>, now: DateTime<Utc>) -> bool {
    since_anchor(now.signed_duration_since(acknowledged_at)).map_or(true, |age| age > LONG_GAP)
}
