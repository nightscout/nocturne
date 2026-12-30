//! An answer that outlasts a temporary basal that comes and goes
//! (engine-semantics.md §6.6): the rest of a rule without its temporary
//! basal, the record of what the person answered, and what worse is.

use chrono::{DateTime, Utc};
use rust_decimal::Decimal;
use serde::Deserialize;
use serde_json::{Map, Number, Value, json};

use crate::clock_anomaly::since_anchor;
use crate::context::{SensorContext, check_timestamp};
use crate::engine::{Rule, format_instant};
use crate::enums::{CmpOp, WireEnum};
use crate::eval::glucose::usable_reading_at;
use crate::eval::{Env, TempBasalReading, eval_node, eval_payload};
use crate::leaf_identity::{collect_leaves, collect_leaves_with_polarity};
use crate::lifecycle::Lifecycle;
use crate::long_gap::{Arrival, Gap, LONG_GAP};
use crate::model::{ConditionKind, Node, Payload, decimal_from_number};
use crate::truth::Truth;

/// Below this a low is dangerous in itself, in mg/dL.
const DANGEROUS_LOW: Decimal = Decimal::from_parts(54, 0, 0, false, 0);
/// Above this a high is, in mg/dL.
const DANGEROUS_HIGH: Decimal = Decimal::from_parts(250, 0, 0, false, 0);
const LOW_FELL: Decimal = Decimal::from_parts(10, 0, 0, false, 0);
const DANGEROUS_LOW_FELL: Decimal = Decimal::from_parts(5, 0, 0, false, 0);
const HIGH_ROSE: Decimal = Decimal::from_parts(40, 0, 0, false, 0);

/// Which way is worse for a rule now; both for one that alerts between limits.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
struct Sides {
    low: bool,
    high: bool,
}

impl Sides {
    fn worse(self, answered: Decimal, now: Decimal) -> bool {
        // A difference no decimal holds is not a small one.
        let by = |from: Decimal, to: Decimal, bound: Decimal| {
            from.checked_sub(to).is_none_or(|by| by >= bound)
        };
        let lower = self.low
            && now < answered
            && (by(answered, now, LOW_FELL)
                || (now < DANGEROUS_LOW
                    && (answered >= DANGEROUS_LOW || by(answered, now, DANGEROUS_LOW_FELL))));
        let higher = self.high
            && now > answered
            && (by(now, answered, HIGH_ROSE)
                || (now > DANGEROUS_HIGH && answered <= DANGEROUS_HIGH));
        lower || higher
    }
}

/// A body without its temporary basal, for one evaluation.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Rest {
    pub(crate) truth: Truth,
    rule: u64,
    /// The usable reading, when the rest is true on it and worse can be told.
    reading: Option<(DateTime<Utc>, Decimal)>,
    sides: Sides,
}

impl Rest {
    /// `env` is the body's, over timers that may be thrown away.
    pub(crate) fn of(rule: &Rule, body: &Node, ctx: &SensorContext, env: &mut Env) -> Self {
        env.temp_basal = TempBasalReading::Absent;
        env.excursion_open = true;
        let root = rule.condition_type.name();
        let truth = eval_payload(body.payload(), root, env);
        let mut sides = Sides::default();
        for (leaf, negated) in collect_leaves_with_polarity(body) {
            let Payload::Threshold(p) = leaf.payload() else {
                continue;
            };
            env.negated = negated;
            if eval_node(leaf, root, env).known() != Some(!negated) {
                continue;
            }
            match p.operator {
                CmpOp::Lt | CmpOp::Le => *side(&mut sides, negated) = true,
                CmpOp::Gt | CmpOp::Ge => *side(&mut sides, !negated) = true,
                CmpOp::Eq => {}
            }
        }
        Rest {
            truth,
            rule: fingerprint(rule),
            reading: usable_reading_at(ctx, rule.glucose_freshness, env.now)
                .zip(ctx.latest_value)
                .filter(|_| truth.is_true() && sides != Sides::default()),
            sides,
        }
    }

    /// The record an unanswered excursion leaves, after `last`. Without a
    /// reading it is the last one, broken: an answer now is still to that glucose.
    pub(crate) fn record(
        &self,
        last: Option<ThroughDoubt>,
        arrivals: &[Arrival],
        now: DateTime<Utc>,
    ) -> Option<ThroughDoubt> {
        let Some((at, mgdl)) = self.reading else {
            return last.map(|last| ThroughDoubt {
                broken: true,
                before: None,
                ..last
            });
        };
        let last = last.filter(|last| last.rule == self.rule);
        Some(ThroughDoubt {
            rule: self.rule,
            at,
            mgdl,
            judged_at: last.map_or(now, |last| last.judged_at(at, mgdl, now)),
            before: last
                .filter(|last| {
                    !last.broken
                        && !Gap {
                            from: last.at,
                            to: at,
                        }
                        .is_long(arrivals, now)
                })
                .and_then(|last| last.before(at, mgdl)),
            answered_mgdl: None,
            worse: false,
            broken: false,
            answer: None,
        })
    }

    /// The record of an answer that has none, so that a fall from here on is
    /// told.
    pub(crate) fn record_late(&self, now: DateTime<Utc>) -> Option<ThroughDoubt> {
        self.record(None, &[], now).map(|record| ThroughDoubt {
            broken: true,
            ..record
        })
    }
}

fn side(sides: &mut Sides, high: bool) -> &mut bool {
    if high {
        &mut sides.high
    } else {
        &mut sides.low
    }
}

pub(crate) fn reads_temp_basal(tree: &Node) -> bool {
    collect_leaves(tree)
        .iter()
        .any(|leaf| leaf.kind() == ConditionKind::TempBasal)
}

/// FNV-1a over the rule as it is judged (engine-semantics.md §6.6).
fn fingerprint(rule: &Rule) -> u64 {
    let text = json!([
        rule.condition_type.name(),
        rule.condition_params,
        rule.auto_resolve_enabled,
        rule.auto_resolve_params,
        rule.on_unknown.name(),
        rule.glucose_freshness.num_minutes(),
        rule.enabled_at.map(format_instant),
        rule.severity.map(crate::supersession::Severity::name),
    ])
    .to_string();
    text.bytes().fold(0xcbf2_9ce4_8422_2325, |hash, byte| {
        (hash ^ u64::from(byte)).wrapping_mul(0x0100_0000_01b3)
    })
}

/// A reading that is no longer the newest judged.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct Before {
    judged_at: DateTime<Utc>,
    mgdl: Decimal,
}

/// What the tracker keeps so that an answer can outlast the close a known
/// temporary basal makes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThroughDoubt {
    rule: u64,
    /// The newest usable reading on which the rest of the rule was true.
    at: DateTime<Utc>,
    mgdl: Decimal,
    /// The first evaluation that judged that reading.
    judged_at: DateTime<Utc>,
    /// The reading judged before that one, which an answer that reached the
    /// host late can be to.
    before: Option<Before>,
    /// The glucose of the latest answer.
    answered_mgdl: Option<Decimal>,
    /// The glucose got worse while the root was not true.
    worse: bool,
    /// The answer cannot outlast the excursion.
    broken: bool,
    /// What the closed excursion's lifecycle was; only with none open.
    pub(crate) answer: Option<Lifecycle>,
}

impl ThroughDoubt {
    /// The record after an evaluation that found `rest`, for the answer in
    /// `lifecycle`.
    pub(crate) fn check(
        self,
        rest: &Rest,
        lifecycle: &Lifecycle,
        arrivals: &[Arrival],
        now: DateTime<Utc>,
    ) -> Self {
        let unsure = |from| since_anchor(now.signed_duration_since(from)).is_err();
        let old = |at| now.signed_duration_since(at) > LONG_GAP;
        let long = match rest.reading {
            Some((to, _)) => Gap { from: self.at, to }.is_long(arrivals, now) || old(to),
            None => old(self.at),
        };
        let failed = rest.truth.is_false()
            || (rest.truth.is_true() && rest.reading.is_none())
            || self.rule != rest.rule
            || long
            || unsure(self.at)
            || lifecycle.acknowledged_at.is_some_and(unsure);
        let answered = self.answered_mgdl.unwrap_or(self.mgdl);
        let (at, mgdl) = rest
            .reading
            .map_or((self.at, self.mgdl), |(at, mgdl)| (self.at.max(at), mgdl));
        ThroughDoubt {
            rule: rest.rule,
            at: if unsure(self.at) { at.min(now) } else { at },
            mgdl,
            judged_at: rest
                .reading
                .map_or(self.judged_at, |(at, mgdl)| self.judged_at(at, mgdl, now)),
            before: rest
                .reading
                .filter(|_| !failed)
                .and_then(|(at, mgdl)| self.before(at, mgdl)),
            answered_mgdl: Some(answered),
            worse: self.worse
                || rest
                    .reading
                    .is_some_and(|(_, mgdl)| rest.sides.worse(answered, mgdl)),
            broken: self.broken || failed,
            answer: self.answer,
        }
    }

    /// Whether the answer can outlast the excursion.
    pub(crate) fn holds(&self) -> bool {
        !self.worse && !self.broken
    }

    pub(crate) fn is_worse(&self) -> bool {
        self.worse
    }

    /// Whether the reading at `at` is the newest one judged already.
    fn is_newest(&self, at: DateTime<Utc>, mgdl: Decimal) -> bool {
        at <= self.at && mgdl == self.mgdl
    }

    fn judged_at(&self, at: DateTime<Utc>, mgdl: Decimal, now: DateTime<Utc>) -> DateTime<Utc> {
        if self.is_newest(at, mgdl) {
            self.judged_at.min(now)
        } else {
            now
        }
    }

    /// The reading judged before the one at `at`.
    fn before(&self, at: DateTime<Utc>, mgdl: Decimal) -> Option<Before> {
        if self.is_newest(at, mgdl) {
            self.before
        } else {
            Some(Before {
                judged_at: self.judged_at,
                mgdl: self.mgdl,
            })
        }
    }

    /// After an answer given at `now`, which is to the newest reading judged by
    /// then. With none known, nobody can say that the glucose is not worse. A
    /// broken record stays so: what broke it can be the end of the low.
    pub(crate) fn answered(self, now: DateTime<Utc>) -> Self {
        let seen = if now >= self.judged_at {
            Some(self.mgdl)
        } else {
            self.before.filter(|b| now >= b.judged_at).map(|b| b.mgdl)
        };
        ThroughDoubt {
            answered_mgdl: seen.or(Some(self.mgdl)),
            worse: seen.is_none(),
            ..self
        }
    }

    /// Of an excursion that a temporary basal closes with `lifecycle`.
    pub(crate) fn closed(self, lifecycle: Lifecycle) -> Option<Self> {
        (lifecycle.is_answered() && self.holds()).then_some(ThroughDoubt {
            answer: Some(Lifecycle {
                silenced_since: None,
                watched_until: None,
                ..lifecycle
            }),
            ..self
        })
    }

    /// The lifecycle of the excursion that a doubt alone opens.
    pub(crate) fn reopened(&self) -> Option<Lifecycle> {
        self.answer.map(|answer| Lifecycle {
            watched_until: answer.acknowledged_at.map(|_| self.at),
            ..answer
        })
    }

    /// Once the next excursion has the answer.
    pub(crate) fn taken(self) -> Self {
        ThroughDoubt {
            answer: None,
            ..self
        }
    }

    #[must_use]
    pub fn to_json(&self) -> Value {
        // One spelling, whichever the host's reading had.
        let number = |d: Decimal| {
            d.normalize()
                .to_string()
                .parse::<Number>()
                .map_or(Value::Null, Value::Number)
        };
        let mut o = Map::new();
        o.insert("rule".into(), format!("{:016x}", self.rule).into());
        o.insert("at".into(), format_instant(self.at).into());
        o.insert("mgdl".into(), number(self.mgdl));
        o.insert("judged_at".into(), format_instant(self.judged_at).into());
        if let Some(before) = self.before {
            o.insert(
                "before".into(),
                json!({
                    "judged_at": format_instant(before.judged_at),
                    "mgdl": number(before.mgdl),
                }),
            );
        }
        if let Some(mgdl) = self.answered_mgdl {
            o.insert("answered_mgdl".into(), number(mgdl));
        }
        if self.worse {
            o.insert("worse".into(), true.into());
        }
        if self.broken {
            o.insert("broken".into(), true.into());
        }
        if let Some(answer) = self.answer {
            let mut lifecycle = Map::new();
            answer.write(&mut lifecycle);
            o.insert("answer".into(), Value::Object(lifecycle));
        }
        Value::Object(o)
    }

    /// `None` for anything [`ThroughDoubt::to_json`] cannot have written.
    #[must_use]
    pub fn read(stored: &Value) -> Option<Self> {
        let wire = WireThroughDoubt::deserialize(stored).ok()?;
        let instant = |at| check_timestamp(at, "through_doubt").ok();
        let maybe = |at: Option<DateTime<Utc>>| match at {
            Some(at) => instant(at).map(Some),
            None => Some(None),
        };
        let answer = match wire.answer {
            None => None,
            Some(a) => Some(Lifecycle {
                acknowledged_at: maybe(a.acknowledged_at)?,
                snoozed_until: maybe(a.snoozed_until)?,
                snooze_count: a.snooze_count,
                renotify_count: a.renotify_count,
                renotify_from: maybe(a.renotify_from)?,
                ..Lifecycle::default()
            }),
        };
        let fingerprint = Some(&wire.rule)
            .filter(|r| r.len() == 16 && !r.starts_with('+'))
            .and_then(|r| u64::from_str_radix(r, 16).ok())?;
        Some(ThroughDoubt {
            rule: fingerprint,
            at: instant(wire.at)?,
            mgdl: decimal_from_number(&wire.mgdl)?,
            judged_at: instant(wire.judged_at)?,
            before: match &wire.before {
                Some(b) => Some(Before {
                    judged_at: instant(b.judged_at)?,
                    mgdl: decimal_from_number(&b.mgdl)?,
                }),
                None => None,
            },
            answered_mgdl: match &wire.answered_mgdl {
                Some(n) => Some(decimal_from_number(n)?),
                None => None,
            },
            worse: wire.worse,
            broken: wire.broken,
            answer,
        })
    }
}

#[derive(Deserialize)]
struct WireThroughDoubt {
    rule: String,
    at: DateTime<Utc>,
    mgdl: Number,
    judged_at: DateTime<Utc>,
    #[serde(default)]
    before: Option<WireBefore>,
    #[serde(default)]
    answered_mgdl: Option<Number>,
    #[serde(default)]
    worse: bool,
    #[serde(default)]
    broken: bool,
    #[serde(default)]
    answer: Option<WireAnswer>,
}

#[derive(Deserialize)]
struct WireBefore {
    judged_at: DateTime<Utc>,
    mgdl: Number,
}

#[derive(Deserialize)]
struct WireAnswer {
    #[serde(default)]
    acknowledged_at: Option<DateTime<Utc>>,
    #[serde(default)]
    snoozed_until: Option<DateTime<Utc>>,
    #[serde(default)]
    snooze_count: u32,
    #[serde(default)]
    renotify_count: u32,
    #[serde(default)]
    renotify_from: Option<DateTime<Utc>>,
}
