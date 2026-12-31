//! An open excursion's lifecycle after it opens (engine-semantics.md §6.5):
//! its acknowledgement, its snooze, and what a lapsed snooze becomes. They
//! belong to the one excursion, so every open and every close of the state
//! machine clears them.

use std::cmp::Ordering;

use chrono::{DateTime, TimeDelta, Utc};
use rust_decimal::Decimal;
use serde::Deserialize;
use serde_json::{Map, Number, Value};
use uuid::Uuid;

use crate::clock_anomaly::ClockAnchor;
use crate::engine::format_instant;
use crate::enums::CmpOp;
use crate::eval::DEFAULT_GLUCOSE_FRESHNESS;
use crate::long_gap::{self, Arrival, Gap, Judged};
use crate::model::{ConditionKind, Margined, Payload, decimal_from_number, parse_payload};
use crate::renotify::Renotify;
use crate::supersession::Supersession;

/// The open excursion's acknowledgement and snooze.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Lifecycle {
    /// The first acknowledgement's instant; a later one keeps it.
    pub acknowledged_at: Option<DateTime<Utc>>,
    /// The snooze's end, exclusive: the excursion is snoozed while
    /// `now < snoozed_until`.
    pub snoozed_until: Option<DateTime<Utc>>,
    /// Manual snoozes and smart-snooze extensions alike, capped by
    /// [`SnoozePolicy::max_count`].
    pub snooze_count: u32,
    /// Since when the engine has found the excursion silent
    /// (engine-semantics.md §6.5.6); absent while it has not. Set by a silent
    /// opening or a `supersession` action and cleared by the action that
    /// finds the silence over, so a release is decided once.
    pub silenced_since: Option<DateTime<Utc>>,
    /// Interval repeats so far (engine-semantics.md §6.5.7); a snooze lapse
    /// and a release re-notify without counting.
    pub renotify_count: u32,
    /// Where the repeat interval runs from: the last notification sent for
    /// the excursion, a resume from hysteresis after it, or the first instant
    /// the engine saw the excursion able to repeat under a `renotify` it had
    /// no clock for. Absent while the excursion has no clock.
    pub renotify_from: Option<DateTime<Utc>>,
    /// Where a gap in what the acknowledged excursion's rule is judged on
    /// runs from (engine-semantics.md §6.5.8); absent while it is not
    /// acknowledged, or nothing has been judged since it was.
    pub watched_until: Option<DateTime<Utc>>,
}

impl Lifecycle {
    /// Whether somebody acknowledged or snoozed the excursion, and neither has
    /// been taken away.
    #[must_use]
    pub fn is_answered(&self) -> bool {
        self.acknowledged_at.is_some() || self.snoozed_until.is_some()
    }

    /// Ends the answer to glucose that has since got worse (engine-semantics.md
    /// §6.6); the alert starts over.
    pub(crate) fn end_answer(
        &mut self,
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> GapOutcome {
        let sends = self.silenced_since.is_none();
        let clock = renotify.is_some() || self.renotify_from.is_some();
        *self = Lifecycle {
            silenced_since: self.silenced_since,
            renotify_from: if sends && clock {
                Some(now)
            } else {
                self.renotify_from
            },
            ..Lifecycle::default()
        };
        GapOutcome {
            acknowledgement_ended: true,
            renotify: sends.then_some(Renotification {
                cause: RenotifyCause::Worse,
                count: 0,
                level: 0,
            }),
            ahead: None,
        }
    }

    /// Writes the fields that are set: an empty lifecycle writes nothing.
    pub fn write(&self, into: &mut Map<String, Value>) {
        if let Some(at) = self.acknowledged_at {
            into.insert("acknowledged_at".into(), format_instant(at).into());
        }
        if let Some(at) = self.snoozed_until {
            into.insert("snoozed_until".into(), format_instant(at).into());
        }
        if self.snooze_count > 0 {
            into.insert("snooze_count".into(), self.snooze_count.into());
        }
        if let Some(at) = self.silenced_since {
            into.insert("silenced_since".into(), format_instant(at).into());
        }
        if self.renotify_count > 0 {
            into.insert("renotify_count".into(), self.renotify_count.into());
        }
        if let Some(at) = self.renotify_from {
            into.insert("renotify_from".into(), format_instant(at).into());
        }
        if let Some(at) = self.watched_until {
            into.insert("watched_until".into(), format_instant(at).into());
        }
    }

    /// What an evaluation that found the open excursion's root `met` or not
    /// does to its acknowledgement (engine-semantics.md §6.5.8). `renotify`
    /// says whether the rule repeats, so the alert's clock starts.
    pub(crate) fn judge(
        &mut self,
        met: bool,
        judged: Judged,
        arrivals: &[Arrival],
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> GapOutcome {
        let Some(acknowledged_at) = self.acknowledged_at else {
            self.watched_until = None;
            return GapOutcome::default();
        };
        let ahead = self.watched_until.and_then(|at| long_gap::ahead(at, now));
        let Some(gap) = Gap::of(judged, self.watched_until, acknowledged_at, now) else {
            return GapOutcome::default();
        };
        if !gap.is_long(arrivals, now) || !long_gap::acknowledged_long_ago(acknowledged_at, now) {
            self.watched_until = match judged {
                Judged::At(at) => self.watched_until.max(at),
                Judged::Held(_) => None,
            };
            return GapOutcome {
                ahead,
                ..GapOutcome::default()
            };
        }
        if !met {
            self.watched_until = Some(gap.from);
            return GapOutcome {
                ahead,
                ..GapOutcome::default()
            };
        }
        self.acknowledged_at = None;
        self.watched_until = None;
        self.renotify_count = 0;
        let sends = self.snoozed_until.is_none() && self.silenced_since.is_none();
        if sends && (renotify.is_some() || self.renotify_from.is_some()) {
            self.renotify_from = Some(now);
        }
        GapOutcome {
            acknowledgement_ended: true,
            renotify: sends.then_some(Renotification {
                cause: RenotifyCause::Gap,
                count: 0,
                level: 0,
            }),
            ahead,
        }
    }

    /// Whether the excursion can repeat: active, unacknowledged, unsnoozed
    /// and not silent.
    fn can_repeat(&self, open: Open) -> bool {
        open == Open::Active
            && self.acknowledged_at.is_none()
            && self.snoozed_until.is_none()
            && self.silenced_since.is_none()
    }

    /// Where the next interval repeat falls while one can fall: the excursion
    /// able to repeat and with a clock.
    #[must_use]
    pub(crate) fn repeat_due_at(&self, open: Open, renotify: &Renotify) -> Option<DateTime<Utc>> {
        if !self.can_repeat(open) {
            return None;
        }
        self.renotify_from?.checked_add_signed(renotify.interval())
    }

    /// The interval repeat due at `now`, if one is: it counts, and the clock
    /// runs from `now`. An excursion able to repeat with no clock gets one
    /// from `now`, so a policy added to an open alert repeats one interval
    /// after the engine first sees it, not at once.
    pub(crate) fn repeat(
        &mut self,
        open: Open,
        renotify: &Renotify,
        now: DateTime<Utc>,
    ) -> Option<Renotification> {
        if !self.can_repeat(open) {
            return None;
        }
        if self.renotify_from.is_none() {
            self.renotify_from = Some(now);
            return None;
        }
        let due = self.repeat_due_at(open, renotify)?;
        if now < due {
            return None;
        }
        self.renotify_count = self.renotify_count.saturating_add(1);
        self.renotify_from = Some(now);
        Some(Renotification {
            cause: RenotifyCause::Interval,
            count: self.renotify_count,
            level: renotify.level(self.renotify_count),
        })
    }

    /// A lapse or a release re-notifies at the current level without
    /// counting, and the interval runs again from it.
    fn renotified(
        &mut self,
        cause: RenotifyCause,
        renotify: Option<&Renotify>,
        now: DateTime<Utc>,
    ) -> Renotification {
        if renotify.is_some() {
            self.renotify_from = Some(now);
        }
        Renotification {
            cause,
            count: self.renotify_count,
            level: renotify.map_or(0, |r| r.level(self.renotify_count)),
        }
    }
}

/// What a gap check ([`Lifecycle::judge`]) or worse glucose
/// ([`Lifecycle::end_answer`]) ended.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
#[must_use]
pub struct GapOutcome {
    pub acknowledgement_ended: bool,
    /// The alert sent again, unless a snooze or a silence sends it later.
    pub renotify: Option<Renotification>,
    /// A `watched_until` beyond the clock tolerance ahead of `now`.
    pub(crate) ahead: Option<(ClockAnchor, TimeDelta)>,
}

/// Mirrored by `defaultClientConfig()` in the web app's `alerts/types.ts`.
pub const DEFAULT_EXTEND_MINUTES: u32 = 10;

/// Mirrored by `defaultClientConfig()` in the web app's `alerts/types.ts`.
pub const DEFAULT_MAX_COUNT: u32 = 3;

/// What a rule's `client_configuration.snooze.conditions` holds.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SnoozeConditions {
    /// Absent, `null` or an empty list: the trend gate decides an extension.
    None,
    /// A list with at least one condition, which the host evaluates.
    Configured,
    /// Neither a list nor `null`. The snooze ends rather than fall back to
    /// the trend gate, which would extend on a basis nobody configured.
    Unreadable,
}

/// A rule's `client_configuration.snooze` section. Read per field: a field of
/// the wrong JSON kind takes its default alone and marks the policy
/// `malformed`, so one bad field never discards the others.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SnoozePolicy {
    pub smart_snooze: bool,
    pub extend_minutes: u32,
    pub max_count: u32,
    pub conditions: SnoozeConditions,
    pub malformed: bool,
}

impl Default for SnoozePolicy {
    fn default() -> Self {
        SnoozePolicy {
            smart_snooze: false,
            extend_minutes: DEFAULT_EXTEND_MINUTES,
            max_count: DEFAULT_MAX_COUNT,
            conditions: SnoozeConditions::None,
            malformed: false,
        }
    }
}

impl SnoozePolicy {
    /// The policy in a rule's `client_configuration`: the JSON object, or the
    /// JSON text a host stores it as. Absent, `null` or blank text is the
    /// default; text that is not JSON, or a `snooze` that is not an object, is
    /// the default marked malformed.
    #[must_use]
    pub fn parse(client_configuration: Option<&Value>) -> Self {
        match client_configuration {
            None | Some(Value::Null) => Self::default(),
            Some(Value::String(text)) if text.trim().is_empty() => Self::default(),
            Some(Value::String(text)) => serde_json::from_str::<Value>(text)
                .map_or_else(|_| Self::malformed(), |root| Self::of_root(&root)),
            Some(root) => Self::of_root(root),
        }
    }

    fn malformed() -> Self {
        SnoozePolicy {
            malformed: true,
            ..Self::default()
        }
    }

    fn of_root(root: &Value) -> Self {
        let Some(section) = root.as_object().and_then(|o| o.get("snooze")) else {
            return Self::default();
        };
        let Value::Object(snooze) = section else {
            return Self::malformed();
        };
        let mut malformed = false;
        let smart_snooze = match snooze.get("smartSnooze") {
            None => false,
            Some(Value::Bool(on)) => *on,
            Some(_) => {
                malformed = true;
                false
            }
        };
        let extend_minutes = read_int(
            snooze.get("smartSnoozeExtendMinutes"),
            1,
            DEFAULT_EXTEND_MINUTES,
            &mut malformed,
        );
        let max_count = read_int(snooze.get("maxCount"), 0, DEFAULT_MAX_COUNT, &mut malformed);
        let conditions = match snooze.get("conditions") {
            None | Some(Value::Null) => SnoozeConditions::None,
            Some(Value::Array(list)) if list.is_empty() => SnoozeConditions::None,
            Some(Value::Array(_)) => SnoozeConditions::Configured,
            Some(_) => {
                malformed = true;
                SnoozeConditions::Unreadable
            }
        };
        SnoozePolicy {
            smart_snooze,
            extend_minutes,
            max_count,
            conditions,
            malformed,
        }
    }
}

impl SnoozePolicy {
    /// The policy as hosts read it: every field, with `conditions` as
    /// `none`, `configured` or `unreadable`.
    #[must_use]
    pub fn to_json(&self) -> Value {
        let conditions = match self.conditions {
            SnoozeConditions::None => "none",
            SnoozeConditions::Configured => "configured",
            SnoozeConditions::Unreadable => "unreadable",
        };
        let mut o = Map::new();
        o.insert("smart_snooze".into(), self.smart_snooze.into());
        o.insert("extend_minutes".into(), self.extend_minutes.into());
        o.insert("max_count".into(), self.max_count.into());
        o.insert("conditions".into(), conditions.into());
        o.insert("malformed".into(), self.malformed.into());
        Value::Object(o)
    }
}

/// A JSON integer from `min` up to `i32::MAX`; absent is `fallback`, and any
/// other value is `fallback` and marks the policy malformed.
fn read_int(value: Option<&Value>, min: u32, fallback: u32, malformed: &mut bool) -> u32 {
    let Some(value) = value else {
        return fallback;
    };
    let read = value
        .as_i64()
        .and_then(|n| i32::try_from(n).ok())
        .and_then(|n| u32::try_from(n).ok())
        .filter(|&n| n >= min);
    read.unwrap_or_else(|| {
        *malformed = true;
        fallback
    })
}

/// One canonical reading for the trend gate.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(try_from = "WireReading")]
pub struct TrendReading {
    pub at: DateTime<Utc>,
    /// In mg/dL. `None`, zero or below is a reading with no glucose value (a
    /// sensor error or warm-up), which is not a point.
    pub mgdl: Option<Decimal>,
}

#[derive(Deserialize)]
struct WireReading {
    at: DateTime<Utc>,
    #[serde(default)]
    mgdl: Option<Number>,
}

impl TryFrom<WireReading> for TrendReading {
    type Error = String;

    fn try_from(w: WireReading) -> Result<Self, String> {
        let mgdl = w
            .mgdl
            .map(|n| decimal_from_number(&n).ok_or("invalid decimal for reading mgdl"))
            .transpose()?;
        Ok(TrendReading { at: w.at, mgdl })
    }
}

/// How far before the newest reading the gate's two slots are centred.
pub const TREND_SHORT_LOOKBACK: TimeDelta = TimeDelta::minutes(5);

/// The long slot's centre before the newest reading.
pub const TREND_LONG_LOOKBACK: TimeDelta = TimeDelta::minutes(10);

/// Half the width of each slot: the two tile 2.5 to 12.5 minutes before the
/// newest reading.
pub const TREND_SLOT_TOLERANCE: TimeDelta = TimeDelta::seconds(150);

/// How far before `now` a host fetches readings for the gate to see both
/// slots of a newest reading as old as it accepts:
/// [`DEFAULT_GLUCOSE_FRESHNESS`] + [`TREND_LONG_LOOKBACK`] +
/// [`TREND_SLOT_TOLERANCE`].
pub const TREND_HISTORY: TimeDelta = TimeDelta::seconds(1470);

/// What the trend gate found; only `Recovering` extends.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TrendOutcome {
    Recovering,
    NotRecovering,
    InsufficientData,
    NotApplicable,
}

/// Whether glucose is moving back toward range clearly enough to extend a
/// lapsed smart snooze that configures no conditions (engine-semantics.md
/// §6.5). xDrip's `trendingToAlertEnd` on wall-clock spans rather than
/// reading counts, since 1-minute and 5-minute sensors alike reach it. The
/// asymmetry is xDrip's: a high may be held by almost any fall, a low only by
/// a clear rise, so sensor noise never keeps a low quiet.
#[must_use]
pub fn trend_gate(
    condition_type: &str,
    condition_params: &Value,
    readings: &[TrendReading],
    now: DateTime<Utc>,
) -> TrendOutcome {
    let Some(side) = threshold_side(condition_type, condition_params) else {
        return TrendOutcome::NotApplicable;
    };
    let points: Vec<(DateTime<Utc>, Decimal)> = readings
        .iter()
        .filter_map(|r| r.mgdl.filter(|v| *v > Decimal::ZERO).map(|v| (r.at, v)))
        .collect();
    let Some((latest_at, latest)) =
        points
            .iter()
            .copied()
            .reduce(|newest, p| match p.0.cmp(&newest.0) {
                Ordering::Greater => p,
                Ordering::Less => newest,
                Ordering::Equal => (p.0, side.further_out(p.1, newest.1)),
            })
    else {
        return TrendOutcome::InsufficientData;
    };
    if now.signed_duration_since(latest_at) > DEFAULT_GLUCOSE_FRESHNESS {
        return TrendOutcome::InsufficientData;
    }
    let (Some(short), Some(long)) = (
        closest_to(&points, side, latest_at, TREND_SHORT_LOOKBACK),
        closest_to(&points, side, latest_at, TREND_LONG_LOOKBACK),
    ) else {
        return TrendOutcome::InsufficientData;
    };
    let toward_range = |from: Decimal, to: Decimal| match side {
        Side::Below => to.checked_sub(from),
        Side::Above => from.checked_sub(to),
    };
    let (Some(over_short), Some(over_long)) =
        (toward_range(short, latest), toward_range(long, latest))
    else {
        return TrendOutcome::InsufficientData;
    };
    let (short_limit, long_limit) = match side {
        Side::Below => (Decimal::from(4), Decimal::from(10)),
        Side::Above => (Decimal::ONE, Decimal::from(2)),
    };
    let recovering = over_short > short_limit || over_long > long_limit;
    if recovering {
        TrendOutcome::Recovering
    } else {
        TrendOutcome::NotRecovering
    }
}

#[derive(Clone, Copy)]
enum Side {
    Below,
    Above,
}

/// Two readings at one instant are settled against extending: the newest is
/// the one further out of range, a slot's the one nearer it, so a duplicate
/// never shows more recovery than either reading alone.
impl Side {
    fn further_out(self, a: Decimal, b: Decimal) -> Decimal {
        match self {
            Self::Below => a.min(b),
            Self::Above => a.max(b),
        }
    }

    fn nearer_in(self, a: Decimal, b: Decimal) -> Decimal {
        match self {
            Self::Below => a.max(b),
            Self::Above => a.min(b),
        }
    }
}

/// The side of a `threshold` rule's limit it alerts on: `<` and `<=` below,
/// `>` and `>=` above. Any other rule, operator or a body this crate cannot
/// read has none.
fn threshold_side(condition_type: &str, condition_params: &Value) -> Option<Side> {
    if ConditionKind::from_wire(condition_type) != Some(ConditionKind::Threshold) {
        return None;
    }
    let Ok(Payload::Threshold(payload)) = parse_payload(ConditionKind::Threshold, condition_params)
    else {
        return None;
    };
    match payload.operator() {
        CmpOp::Lt | CmpOp::Le => Some(Side::Below),
        CmpOp::Gt | CmpOp::Ge => Some(Side::Above),
        CmpOp::Eq => None,
    }
}

/// The point closest to `lookback` before `latest_at`, within
/// [`TREND_SLOT_TOLERANCE`] of it inclusive. Of two equally close, the later.
fn closest_to(
    points: &[(DateTime<Utc>, Decimal)],
    side: Side,
    latest_at: DateTime<Utc>,
    lookback: TimeDelta,
) -> Option<Decimal> {
    let target = latest_at.checked_sub_signed(lookback)?;
    points
        .iter()
        .map(|&(at, mgdl)| (at.signed_duration_since(target).abs(), at, mgdl))
        .filter(|&(distance, _, _)| distance <= TREND_SLOT_TOLERANCE)
        .reduce(|best, p| match p.0.cmp(&best.0).then(best.1.cmp(&p.1)) {
            Ordering::Less => p,
            Ordering::Greater => best,
            Ordering::Equal => (p.0, p.1, side.nearer_in(p.2, best.2)),
        })
        .map(|(_, _, mgdl)| mgdl)
}

/// The host's evaluation of a rule's snooze conditions at a lapse.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ConditionsResult {
    Met,
    NotMet,
    Unknown,
}

impl ConditionsResult {
    #[must_use]
    pub fn from_wire(s: &str) -> Option<Self> {
        match s {
            "met" => Some(Self::Met),
            "not_met" => Some(Self::NotMet),
            "unknown" => Some(Self::Unknown),
            _ => None,
        }
    }
}

/// What a lapse reads besides the excursion's lifecycle.
#[derive(Debug, Clone, PartialEq)]
pub struct Lapse {
    pub policy: SnoozePolicy,
    /// The rule's root `condition_type` and payload-only `condition_params`,
    /// for the trend gate.
    pub condition_type: String,
    pub condition_params: Value,
    /// The host's canonical readings over at least [`TREND_HISTORY`] before
    /// `now`, in any order and duplicates allowed.
    pub readings: Vec<TrendReading>,
    /// The snooze conditions' evaluation; `None` when the host has not
    /// evaluated them.
    pub conditions: Option<ConditionsResult>,
    /// What a lapse that would re-notify reads to end quietly while the rule
    /// is silent; absent, the rule is not.
    pub supersession: Option<Supersession>,
}

/// An action on the open excursion's lifecycle.
#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(try_from = "WireAction")]
pub enum Action {
    Acknowledge,
    Snooze {
        minutes: u32,
        policy: SnoozePolicy,
    },
    SnoozeLapsed(Lapse),
    /// Whether the rule is silent now: records a silence that began and
    /// decides one that ended (engine-semantics.md §6.5.6).
    Supersession(Supersession),
    /// Whether an interval repeat is due (engine-semantics.md §6.5.7).
    Repeat,
}

impl Action {
    /// The snooze policy the action read, when it reads one.
    #[must_use]
    pub fn policy(&self) -> Option<&SnoozePolicy> {
        match self {
            Action::Acknowledge | Action::Supersession(_) | Action::Repeat => None,
            Action::Snooze { policy, .. } => Some(policy),
            Action::SnoozeLapsed(lapse) => Some(&lapse.policy),
        }
    }

    /// The supersession the action reads, which needs the rule's id.
    #[must_use]
    pub fn supersession(&self) -> Option<&Supersession> {
        match self {
            Action::Supersession(s) => Some(s),
            Action::SnoozeLapsed(lapse) => lapse.supersession.as_ref(),
            Action::Acknowledge | Action::Snooze { .. } | Action::Repeat => None,
        }
    }
}

#[derive(Deserialize)]
struct WireAction {
    #[serde(rename = "type")]
    kind: String,
    #[serde(default)]
    minutes: Option<u32>,
    #[serde(default)]
    client_configuration: Option<Value>,
    #[serde(default)]
    condition_type: Option<String>,
    #[serde(default)]
    condition_params: Value,
    #[serde(default)]
    readings: Vec<TrendReading>,
    #[serde(default)]
    conditions: Option<String>,
    #[serde(default)]
    supersession: Option<Supersession>,
}

impl TryFrom<WireAction> for Action {
    type Error = String;

    fn try_from(w: WireAction) -> Result<Self, String> {
        let policy = || SnoozePolicy::parse(w.client_configuration.as_ref());
        match w.kind.as_str() {
            "acknowledge" => Ok(Action::Acknowledge),
            "snooze" => match w.minutes {
                None => Err("a snooze action needs minutes".into()),
                Some(0) => Err("a snooze action needs minutes above zero".into()),
                Some(minutes) => Ok(Action::Snooze {
                    minutes,
                    policy: policy(),
                }),
            },
            "snooze_lapsed" => {
                let conditions = w
                    .conditions
                    .as_deref()
                    .map(|word| {
                        ConditionsResult::from_wire(word).ok_or_else(|| {
                            format!("unknown conditions result '{}'", word.escape_default())
                        })
                    })
                    .transpose()?;
                Ok(Action::SnoozeLapsed(Lapse {
                    policy: policy(),
                    condition_type: w
                        .condition_type
                        .ok_or("a snooze_lapsed action needs condition_type")?,
                    condition_params: w.condition_params,
                    readings: w.readings,
                    conditions,
                    supersession: w.supersession,
                }))
            }
            "repeat" => Ok(Action::Repeat),
            "supersession" => Ok(Action::Supersession(
                w.supersession
                    .ok_or("a supersession action needs supersession")?,
            )),
            other => Err(format!("unknown action '{}'", other.escape_default())),
        }
    }
}

/// Why a lapsed snooze was extended or not.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LapseReason {
    SmartSnoozeOff,
    MaxCount,
    ConditionsUnreadable,
    ConditionsMet,
    ConditionsNotMet,
    ConditionsUnknown,
    TrendRecovering,
    TrendNotRecovering,
    TrendInsufficientData,
    TrendNotApplicable,
}

impl LapseReason {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            LapseReason::SmartSnoozeOff => "smart-snooze-off",
            LapseReason::MaxCount => "max-count",
            LapseReason::ConditionsUnreadable => "conditions-unreadable",
            LapseReason::ConditionsMet => "conditions-met",
            LapseReason::ConditionsNotMet => "conditions-not-met",
            LapseReason::ConditionsUnknown => "conditions-unknown",
            LapseReason::TrendRecovering => "trend-recovering",
            LapseReason::TrendNotRecovering => "trend-not-recovering",
            LapseReason::TrendInsufficientData => "trend-insufficient-data",
            LapseReason::TrendNotApplicable => "trend-not-applicable",
        }
    }
}

/// Why an ended snooze or an ended silence sends nothing.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Quiet {
    Hysteresis,
    Acknowledged,
    /// The rule is silent (engine-semantics.md §6.5.6).
    Superseded,
    /// A snooze, lapsed or not, whose lapse decides the re-notification.
    Snoozed,
}

impl Quiet {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            Quiet::Hysteresis => "hysteresis",
            Quiet::Acknowledged => "acknowledged",
            Quiet::Superseded => "superseded",
            Quiet::Snoozed => "snoozed",
        }
    }
}

/// What a re-notification follows.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RenotifyCause {
    /// The repeat interval passed since the last notification.
    Interval,
    /// A snooze that lapsed and ended.
    Lapse(LapseReason),
    /// A silence that ended while the excursion stayed open.
    Released,
    /// An acknowledgement that a long gap ended (engine-semantics.md §6.5.8).
    Gap,
    /// Glucose that got worse since the answer (engine-semantics.md §6.6).
    Worse,
}

/// An alert sent again, and how loud.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Renotification {
    pub cause: RenotifyCause,
    /// Interval repeats of the excursion so far, this one included.
    pub count: u32,
    /// The escalation level the count has reached (engine-semantics.md
    /// §6.5.7); 0 for a rule without steps.
    pub level: u8,
}

impl Renotification {
    /// `{type: "renotify", lapse? | released? | interval? | after_gap? | worse?, count?, level?}`,
    /// `count` and `level` only above 0.
    #[must_use]
    pub fn to_json(self) -> Value {
        let mut o = Map::new();
        o.insert("type".into(), "renotify".into());
        match self.cause {
            RenotifyCause::Lapse(lapse) => {
                o.insert("lapse".into(), lapse.wire().into());
            }
            RenotifyCause::Released => {
                o.insert("released".into(), true.into());
            }
            RenotifyCause::Interval => {
                o.insert("interval".into(), true.into());
            }
            RenotifyCause::Gap => {
                o.insert("after_gap".into(), true.into());
            }
            RenotifyCause::Worse => {
                o.insert("worse".into(), true.into());
            }
        }
        if self.count > 0 {
            o.insert("count".into(), self.count.into());
        }
        if self.level > 0 {
            o.insert("level".into(), self.level.into());
        }
        Value::Object(o)
    }
}

/// Why an action changed nothing although it was well formed.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Refusal {
    NoOpenExcursion,
    SnoozeLimit,
}

impl Refusal {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            Refusal::NoOpenExcursion => "no_open_excursion",
            Refusal::SnoozeLimit => "snooze_limit",
        }
    }
}

/// What an action did to the lifecycle.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[must_use]
pub enum ActOutcome {
    /// Nothing changed: an excursion already acknowledged, or a snooze not
    /// lapsed or not taken.
    None,
    Acknowledged,
    Snoozed,
    SnoozeExtended(LapseReason),
    /// The snooze ended and nothing is sent.
    SnoozeEnded {
        lapse: LapseReason,
        quiet: Quiet,
    },
    /// The alert is sent again.
    Renotify(Renotification),
    /// The rule was found silent, from now.
    Silenced,
    /// The silence ended and nothing is sent.
    SilenceEnded(Quiet),
    /// The lapse needs the snooze conditions evaluated: the host evaluates
    /// them and acts again with the result. Nothing changed.
    ConditionsNeeded,
    Refused(Refusal),
}

impl ActOutcome {
    /// `{type, lapse?, quiet?, refusal?}`; a re-notification is
    /// [`Renotification::to_json`].
    #[must_use]
    pub fn to_json(self) -> Value {
        let (kind, lapse, quiet, refusal) = match self {
            ActOutcome::Renotify(r) => return r.to_json(),
            ActOutcome::None => ("none", None, None, None),
            ActOutcome::Acknowledged => ("acknowledged", None, None, None),
            ActOutcome::Snoozed => ("snoozed", None, None, None),
            ActOutcome::SnoozeExtended(lapse) => ("snooze_extended", Some(lapse), None, None),
            ActOutcome::SnoozeEnded { lapse, quiet } => {
                ("snooze_ended", Some(lapse), Some(quiet), None)
            }
            ActOutcome::Silenced => ("silenced", None, None, None),
            ActOutcome::SilenceEnded(quiet) => ("silence_ended", None, Some(quiet), None),
            ActOutcome::ConditionsNeeded => ("conditions_needed", None, None, None),
            ActOutcome::Refused(refusal) => ("refused", None, None, Some(refusal)),
        };
        let mut o = Map::new();
        o.insert("type".into(), kind.into());
        if let Some(lapse) = lapse {
            o.insert("lapse".into(), lapse.wire().into());
        }
        if let Some(quiet) = quiet {
            o.insert("quiet".into(), quiet.wire().into());
        }
        if let Some(refusal) = refusal {
            o.insert("refusal".into(), refusal.wire().into());
        }
        Value::Object(o)
    }
}

/// Where the open excursion stands, as the lifecycle reads it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Open {
    Active,
    Hysteresis,
}

/// Applies `action` to the `lifecycle` of rule `rule_id`'s open excursion, or
/// refuses it with none (`open` is `None`). `renotify` is the rule's, which a
/// re-notification reads for its level and its clock.
pub(crate) fn act(
    lifecycle: &mut Lifecycle,
    open: Option<Open>,
    rule_id: Uuid,
    action: &Action,
    renotify: Option<&Renotify>,
    now: DateTime<Utc>,
) -> ActOutcome {
    let Some(open) = open else {
        return ActOutcome::Refused(Refusal::NoOpenExcursion);
    };
    match action {
        Action::Acknowledge => {
            if lifecycle.acknowledged_at.is_some() {
                return ActOutcome::None;
            }
            lifecycle.acknowledged_at = Some(now);
            ActOutcome::Acknowledged
        }
        Action::Snooze { minutes, policy } => {
            if lifecycle.snooze_count >= policy.max_count {
                return ActOutcome::Refused(Refusal::SnoozeLimit);
            }
            snooze_for(lifecycle, now, *minutes);
            ActOutcome::Snoozed
        }
        Action::SnoozeLapsed(lapse) => lapsed(lifecycle, open, rule_id, lapse, renotify, now),
        Action::Supersession(s) => supersession(lifecycle, open, s.silent(rule_id), renotify, now),
        Action::Repeat => renotify
            .and_then(|r| lifecycle.repeat(open, r, now))
            .map_or(ActOutcome::None, ActOutcome::Renotify),
    }
}

/// Records a silence that began, or decides one that ended: a release
/// re-notifies an active excursion that is neither acknowledged nor snoozed.
/// A snooze, lapsed or not, leaves the re-notification to its lapse, so the
/// alert is not sent twice. A release in hysteresis keeps the silence, so the
/// same action after the excursion resumes is the release, and a close ends it
/// with nothing sent.
fn supersession(
    lifecycle: &mut Lifecycle,
    open: Open,
    silent: bool,
    renotify: Option<&Renotify>,
    now: DateTime<Utc>,
) -> ActOutcome {
    match (silent, lifecycle.silenced_since) {
        (true, Some(_)) | (false, None) => ActOutcome::None,
        (true, None) => {
            lifecycle.silenced_since = Some(now);
            ActOutcome::Silenced
        }
        (false, Some(_)) if open == Open::Hysteresis => ActOutcome::None,
        (false, Some(_)) => {
            lifecycle.silenced_since = None;
            if lifecycle.acknowledged_at.is_some() {
                ActOutcome::SilenceEnded(Quiet::Acknowledged)
            } else if lifecycle.snoozed_until.is_some() {
                ActOutcome::SilenceEnded(Quiet::Snoozed)
            } else {
                ActOutcome::Renotify(lifecycle.renotified(RenotifyCause::Released, renotify, now))
            }
        }
    }
}

/// `snoozed_until = now + minutes`, one more snooze counted. An end beyond
/// the instant range saturates, which a host's range check then refuses.
fn snooze_for(lifecycle: &mut Lifecycle, now: DateTime<Utc>, minutes: u32) {
    lifecycle.snoozed_until = Some(
        now.checked_add_signed(TimeDelta::minutes(i64::from(minutes)))
            .unwrap_or(DateTime::<Utc>::MAX_UTC),
    );
    lifecycle.snooze_count = lifecycle.snooze_count.saturating_add(1);
}

/// A lapse that re-notifies sends the alert a release would, so it also ends
/// a recorded silence. A lapse that is silent records the silence, so that its
/// release re-notifies.
fn lapsed(
    lifecycle: &mut Lifecycle,
    open: Open,
    rule_id: Uuid,
    lapse: &Lapse,
    renotify: Option<&Renotify>,
    now: DateTime<Utc>,
) -> ActOutcome {
    let Some(until) = lifecycle.snoozed_until else {
        return ActOutcome::None;
    };
    if now < until {
        return ActOutcome::None;
    }
    let policy = &lapse.policy;
    let reason = if !policy.smart_snooze {
        LapseReason::SmartSnoozeOff
    } else if lifecycle.snooze_count >= policy.max_count {
        LapseReason::MaxCount
    } else {
        match policy.conditions {
            SnoozeConditions::Unreadable => LapseReason::ConditionsUnreadable,
            SnoozeConditions::Configured => match lapse.conditions {
                None => return ActOutcome::ConditionsNeeded,
                Some(ConditionsResult::Met) => LapseReason::ConditionsMet,
                Some(ConditionsResult::NotMet) => LapseReason::ConditionsNotMet,
                Some(ConditionsResult::Unknown) => LapseReason::ConditionsUnknown,
            },
            SnoozeConditions::None => match trend_gate(
                &lapse.condition_type,
                &lapse.condition_params,
                &lapse.readings,
                now,
            ) {
                TrendOutcome::Recovering => LapseReason::TrendRecovering,
                TrendOutcome::NotRecovering => LapseReason::TrendNotRecovering,
                TrendOutcome::InsufficientData => LapseReason::TrendInsufficientData,
                TrendOutcome::NotApplicable => LapseReason::TrendNotApplicable,
            },
        }
    };
    if matches!(
        reason,
        LapseReason::ConditionsMet | LapseReason::TrendRecovering
    ) {
        snooze_for(lifecycle, now, policy.extend_minutes);
        return ActOutcome::SnoozeExtended(reason);
    }
    lifecycle.snoozed_until = None;
    if open == Open::Hysteresis {
        ActOutcome::SnoozeEnded {
            lapse: reason,
            quiet: Quiet::Hysteresis,
        }
    } else if lifecycle.acknowledged_at.is_some() {
        ActOutcome::SnoozeEnded {
            lapse: reason,
            quiet: Quiet::Acknowledged,
        }
    } else if lapse
        .supersession
        .as_ref()
        .is_some_and(|s| s.silent(rule_id))
    {
        lifecycle.silenced_since.get_or_insert(now);
        ActOutcome::SnoozeEnded {
            lapse: reason,
            quiet: Quiet::Superseded,
        }
    } else {
        lifecycle.silenced_since = None;
        ActOutcome::Renotify(lifecycle.renotified(RenotifyCause::Lapse(reason), renotify, now))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trend_history_spans_the_freshness_bound_and_the_long_slot() {
        assert_eq!(
            Some(TREND_HISTORY),
            DEFAULT_GLUCOSE_FRESHNESS
                .checked_add(&TREND_LONG_LOOKBACK)
                .and_then(|d| d.checked_add(&TREND_SLOT_TOLERANCE))
        );
    }

    /// A field that cannot be read takes its default and is reported; the
    /// smallest values and an empty list of conditions are read as they are.
    #[test]
    fn a_snooze_policy_reads_each_field_from_its_smallest_value() {
        let read =
            |snooze: Value| SnoozePolicy::parse(Some(&serde_json::json!({ "snooze": snooze })));
        let smallest = SnoozePolicy {
            smart_snooze: true,
            extend_minutes: 1,
            max_count: 0,
            conditions: SnoozeConditions::None,
            malformed: false,
        };
        assert_eq!(
            read(serde_json::json!({
                "smartSnooze": true, "smartSnoozeExtendMinutes": 1, "maxCount": 0, "conditions": []
            })),
            smallest
        );
        assert_eq!(
            read(serde_json::json!({
                "smartSnooze": "yes", "smartSnoozeExtendMinutes": 0, "maxCount": -1
            })),
            SnoozePolicy {
                malformed: true,
                ..SnoozePolicy::default()
            }
        );
    }
}
