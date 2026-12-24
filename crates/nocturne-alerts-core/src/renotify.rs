//! A rule's `renotify` (engine-semantics.md §6.5.7): how often an open alert
//! nobody has answered is sent again, and the level each repeat escalates to.

use chrono::TimeDelta;
use serde::Deserialize;
use serde_json::{Map, Value};

use crate::model::{ParseError, Reason};

/// The shortest repeat interval.
pub const MIN_INTERVAL_MINUTES: u32 = 1;

/// The longest repeat interval, a day.
pub const MAX_INTERVAL_MINUTES: u32 = 1440;

/// The fewest interval repeats a step can wait for.
pub const MIN_STEP_AFTER: u32 = 1;

/// The lowest escalation level.
pub const MIN_LEVEL: u8 = 1;

/// The highest escalation level.
pub const MAX_LEVEL: u8 = 9;

/// The most escalation steps a rule declares.
pub const MAX_STEPS: usize = 9;

/// The limits a `renotify` is held to, in the wire shape a host serves to an
/// editor.
#[must_use]
pub fn limits_json() -> Value {
    serde_json::json!({
        "min_interval_minutes": MIN_INTERVAL_MINUTES,
        "max_interval_minutes": MAX_INTERVAL_MINUTES,
        "max_steps": MAX_STEPS,
        "min_step_after": MIN_STEP_AFTER,
        "min_level": MIN_LEVEL,
        "max_level": MAX_LEVEL,
    })
}

/// The path every problem with a `renotify` is reported at.
pub const RENOTIFY_ROOT: &str = "renotify";

const INTERVAL_MINUTES: &str = "interval_minutes";
const STEPS: &str = "steps";
const AFTER: &str = "after";
const LEVEL: &str = "level";

/// From the `after`th interval repeat on, the excursion is at `level`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct EscalationStep {
    pub after: u32,
    pub level: u8,
}

/// A rule's repeat interval and its escalation steps, `after` and `level`
/// both strictly increasing.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(try_from = "Value")]
pub struct Renotify {
    pub interval_minutes: u32,
    pub steps: Vec<EscalationStep>,
}

impl Renotify {
    /// `{interval_minutes, steps?}`; `steps` absent or `null` is none.
    ///
    /// # Errors
    /// Every problem with it, in order; never empty.
    pub fn parse(value: &Value) -> Result<Self, Vec<ParseError>> {
        let mut issues = Vec::new();
        let Value::Object(o) = value else {
            return Err(vec![ParseError::new(RENOTIFY_ROOT, Reason::NotAnObject)]);
        };
        if o.keys().any(|k| k != INTERVAL_MINUTES && k != STEPS) {
            issues.push(ParseError::new(RENOTIFY_ROOT, Reason::UnknownField));
        }
        let interval_minutes = match o.get(INTERVAL_MINUTES) {
            None | Some(Value::Null) => {
                issues.push(ParseError::new(
                    RENOTIFY_ROOT,
                    Reason::FieldMissing(INTERVAL_MINUTES),
                ));
                None
            }
            Some(v) => match whole(v) {
                None => {
                    issues.push(ParseError::new(
                        RENOTIFY_ROOT,
                        Reason::InvalidField(INTERVAL_MINUTES),
                    ));
                    None
                }
                Some(n)
                    if (i64::from(MIN_INTERVAL_MINUTES)..=i64::from(MAX_INTERVAL_MINUTES))
                        .contains(&n) =>
                {
                    u32::try_from(n).ok()
                }
                Some(_) => {
                    issues.push(ParseError::new(
                        RENOTIFY_ROOT,
                        Reason::OutOfRange(INTERVAL_MINUTES),
                    ));
                    None
                }
            },
        };
        let steps = match o.get(STEPS) {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(list)) => read_steps(list, &mut issues),
            Some(_) => {
                issues.push(ParseError::new(RENOTIFY_ROOT, Reason::InvalidField(STEPS)));
                Vec::new()
            }
        };
        match interval_minutes {
            Some(interval_minutes) if issues.is_empty() => Ok(Renotify {
                interval_minutes,
                steps,
            }),
            _ => Err(issues),
        }
    }

    #[must_use]
    pub fn interval(&self) -> TimeDelta {
        TimeDelta::minutes(i64::from(self.interval_minutes))
    }

    /// The level after `count` interval repeats: the last step reached, or 0.
    #[must_use]
    pub fn level(&self, count: u32) -> u8 {
        self.steps
            .iter()
            .take_while(|s| s.after <= count)
            .last()
            .map_or(0, |s| s.level)
    }

    /// The policy in its wire shape.
    #[must_use]
    pub fn to_json(&self) -> Value {
        let mut o = Map::new();
        o.insert(INTERVAL_MINUTES.into(), self.interval_minutes.into());
        o.insert(
            STEPS.into(),
            self.steps
                .iter()
                .map(|s| {
                    let mut step = Map::new();
                    step.insert(AFTER.into(), s.after.into());
                    step.insert(LEVEL.into(), s.level.into());
                    Value::Object(step)
                })
                .collect(),
        );
        Value::Object(o)
    }
}

impl TryFrom<Value> for Renotify {
    type Error = String;

    fn try_from(value: Value) -> Result<Self, String> {
        Renotify::parse(&value).map_err(|issues| {
            let found: Vec<String> = issues.iter().map(ToString::to_string).collect();
            format!("invalid renotify: {}", found.join("; "))
        })
    }
}

/// A rule's `renotify` as stored: absent or `null` is none.
///
/// # Errors
/// Every problem with it, as [`Renotify::parse`] reports them.
pub fn parse_optional(value: Option<&Value>) -> Result<Option<Renotify>, Vec<ParseError>> {
    match value {
        None | Some(Value::Null) => Ok(None),
        Some(v) => Renotify::parse(v).map(Some),
    }
}

/// Every problem with a rule's `renotify`; empty when it is absent, `null` or
/// valid.
#[must_use]
pub fn validate_renotify(value: Option<&Value>) -> Vec<ParseError> {
    parse_optional(value).err().unwrap_or_default()
}

fn read_steps(list: &[Value], issues: &mut Vec<ParseError>) -> Vec<EscalationStep> {
    if list.len() > MAX_STEPS {
        issues.push(ParseError::new(RENOTIFY_ROOT, Reason::TooMany(STEPS)));
    }
    let mut steps: Vec<EscalationStep> = Vec::with_capacity(list.len());
    let mut last_after: Option<u32> = None;
    let mut last_level: Option<u8> = None;
    for (i, item) in list.iter().enumerate() {
        let path = format!("{RENOTIFY_ROOT}.{STEPS}[{i}]");
        let Value::Object(o) = item else {
            issues.push(ParseError::new(path, Reason::NotAnObject));
            continue;
        };
        if o.keys().any(|k| k != AFTER && k != LEVEL) {
            issues.push(ParseError::new(path.clone(), Reason::UnknownField));
        }
        let after = bounded(
            o,
            AFTER,
            i64::from(MIN_STEP_AFTER),
            i64::from(u32::MAX),
            &path,
            issues,
        )
        .and_then(|n| u32::try_from(n).ok());
        let level = bounded(
            o,
            LEVEL,
            i64::from(MIN_LEVEL),
            i64::from(MAX_LEVEL),
            &path,
            issues,
        )
        .and_then(|n| u8::try_from(n).ok());
        if let Some(after) = after
            && last_after
                .replace(after)
                .is_some_and(|before| after <= before)
        {
            issues.push(ParseError::new(path.clone(), Reason::NotIncreasing(AFTER)));
        }
        if let Some(level) = level
            && last_level
                .replace(level)
                .is_some_and(|before| level <= before)
        {
            issues.push(ParseError::new(path, Reason::NotIncreasing(LEVEL)));
        }
        if let (Some(after), Some(level)) = (after, level) {
            steps.push(EscalationStep { after, level });
        }
    }
    steps
}

/// A whole number from `min` to `max` in `o[field]`, or the problem with it.
fn bounded(
    o: &Map<String, Value>,
    field: &'static str,
    min: i64,
    max: i64,
    path: &str,
    issues: &mut Vec<ParseError>,
) -> Option<i64> {
    let Some(v) = o.get(field).filter(|v| !v.is_null()) else {
        issues.push(ParseError::new(path, Reason::FieldMissing(field)));
        return None;
    };
    let Some(n) = whole(v) else {
        issues.push(ParseError::new(path, Reason::InvalidField(field)));
        return None;
    };
    if (min..=max).contains(&n) {
        Some(n)
    } else {
        issues.push(ParseError::new(path, Reason::OutOfRange(field)));
        None
    }
}

/// A JSON integer.
fn whole(v: &Value) -> Option<i64> {
    v.as_i64()
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn codes(value: &Value) -> Vec<(String, &'static str, Option<&'static str>)> {
        validate_renotify(Some(value))
            .into_iter()
            .map(|e| (e.path, e.reason.code(), e.reason.field()))
            .collect()
    }

    #[test]
    fn the_level_is_the_last_step_reached() {
        let r = Renotify::parse(&json!({
            "interval_minutes": 5,
            "steps": [{ "after": 2, "level": 1 }, { "after": 4, "level": 3 }]
        }))
        .unwrap();
        assert_eq!([0, 1, 2, 3, 4, 9].map(|c| r.level(c)), [0, 0, 1, 1, 3, 3]);
    }

    #[test]
    fn the_interval_is_a_whole_number_of_minutes_up_to_a_day() {
        assert!(codes(&json!({ "interval_minutes": 1 })).is_empty());
        assert!(codes(&json!({ "interval_minutes": 1440 })).is_empty());
        assert_eq!(
            codes(&json!({ "interval_minutes": 0 })),
            [("renotify".into(), "out_of_range", Some("interval_minutes"))]
        );
        assert_eq!(
            codes(&json!({ "interval_minutes": 1441 })),
            [("renotify".into(), "out_of_range", Some("interval_minutes"))]
        );
        assert_eq!(
            codes(&json!({ "interval_minutes": 1.5 })),
            [("renotify".into(), "invalid_field", Some("interval_minutes"))]
        );
        assert_eq!(
            codes(&json!({ "steps": [] })),
            [("renotify".into(), "field_missing", Some("interval_minutes"))]
        );
    }

    #[test]
    fn the_served_limits_are_the_ones_validation_enforces() {
        let limits = limits_json();
        let n = |k: &str| limits[k].as_i64().unwrap();
        let interval = |m: i64| codes(&json!({ "interval_minutes": m }));
        assert!(interval(n("min_interval_minutes")).is_empty());
        assert!(interval(n("max_interval_minutes")).is_empty());
        assert!(!interval(n("min_interval_minutes") - 1).is_empty());
        assert!(!interval(n("max_interval_minutes") + 1).is_empty());
        let level = |l: i64| {
            codes(&json!({ "interval_minutes": 5, "steps": [{ "after": 1, "level": l }] }))
        };
        assert!(level(n("min_level")).is_empty());
        assert!(level(n("max_level")).is_empty());
        assert!(!level(n("min_level") - 1).is_empty());
        assert!(!level(n("max_level") + 1).is_empty());
        let steps = |count: i64| {
            let list: Vec<Value> = (1..=count)
                .map(|i| json!({ "after": i, "level": i.min(i64::from(MAX_LEVEL)) }))
                .collect();
            codes(&json!({ "interval_minutes": 5, "steps": list }))
        };
        let after = |a: i64| {
            codes(&json!({ "interval_minutes": 5, "steps": [{ "after": a, "level": 1 }] }))
        };
        assert!(after(n("min_step_after")).is_empty());
        assert!(!after(n("min_step_after") - 1).is_empty());
        assert!(steps(n("max_steps")).iter().all(|c| c.1 != "too_many"));
        assert_eq!(steps(n("max_steps") + 1)[0].1, "too_many");
    }

    #[test]
    fn steps_increase_strictly_in_after_and_level() {
        assert_eq!(
            codes(&json!({
                "interval_minutes": 5,
                "steps": [{ "after": 2, "level": 2 }, { "after": 2, "level": 2 }]
            })),
            [
                ("renotify.steps[1]".into(), "not_increasing", Some("after")),
                ("renotify.steps[1]".into(), "not_increasing", Some("level")),
            ]
        );
    }

    #[test]
    fn a_step_increases_on_the_step_right_before_it() {
        assert_eq!(
            codes(&json!({
                "interval_minutes": 5,
                "steps": [
                    { "after": 1, "level": 1 },
                    { "after": 5, "level": 5 },
                    { "after": 3, "level": 3 }
                ]
            })),
            [
                ("renotify.steps[2]".into(), "not_increasing", Some("after")),
                ("renotify.steps[2]".into(), "not_increasing", Some("level")),
            ]
        );
    }

    #[test]
    fn a_step_with_one_bad_number_still_increases_by_the_other() {
        let codes = |steps: Value| codes(&json!({ "interval_minutes": 5, "steps": steps }));
        assert_eq!(
            codes(json!([{ "after": 2, "level": 1 }, { "after": 2 }])),
            [
                ("renotify.steps[1]".into(), "field_missing", Some("level")),
                ("renotify.steps[1]".into(), "not_increasing", Some("after")),
            ]
        );
        assert_eq!(
            codes(json!([{ "after": 0, "level": 3 }, { "after": 2, "level": 3 }])),
            [
                ("renotify.steps[0]".into(), "out_of_range", Some("after")),
                ("renotify.steps[1]".into(), "not_increasing", Some("level")),
            ]
        );
    }

    #[test]
    fn every_problem_with_a_step_is_reported_on_that_step() {
        let steps = |steps: Value| codes(&json!({ "interval_minutes": 5, "steps": steps }));
        let first = |code, field| vec![("renotify.steps[0]".to_string(), code, field)];
        assert_eq!(steps(json!([7])), first("not_an_object", None));
        assert_eq!(
            steps(json!([{ "after": 2, "level": 1, "lvl": 3 }])),
            first("unknown_field", None)
        );
        for missing in [
            json!([{ "after": 2 }]),
            json!([{ "after": 2, "level": null }]),
        ] {
            assert_eq!(steps(missing), first("field_missing", Some("level")));
        }
        assert_eq!(
            steps(json!([{ "after": 1.5, "level": 1 }])),
            first("invalid_field", Some("after"))
        );
        assert_eq!(
            steps(json!({ "after": 2, "level": 1 })),
            [("renotify".into(), "invalid_field", Some("steps"))]
        );
    }

    #[test]
    fn a_step_is_after_one_or_more_at_a_level_from_one_to_nine() {
        assert_eq!(
            codes(&json!({
                "interval_minutes": 5,
                "steps": [{ "after": 0, "level": 10 }]
            })),
            [
                ("renotify.steps[0]".into(), "out_of_range", Some("after")),
                ("renotify.steps[0]".into(), "out_of_range", Some("level")),
            ]
        );
        assert_eq!(
            codes(&json!({
                "interval_minutes": 5,
                "steps": [{ "after": 1, "level": 0 }]
            })),
            [("renotify.steps[0]".into(), "out_of_range", Some("level"))]
        );
    }

    #[test]
    fn at_most_nine_steps() {
        let steps: Vec<Value> = (1..=10)
            .map(|n| json!({ "after": n, "level": n.min(9) }))
            .collect();
        let found = codes(&json!({ "interval_minutes": 5, "steps": steps }));
        assert_eq!(
            found.first(),
            Some(&("renotify".into(), "too_many", Some("steps")))
        );
    }

    #[test]
    fn an_unknown_field_is_a_problem() {
        assert_eq!(
            codes(&json!({ "interval_minutes": 5, "repeat": true })),
            [("renotify".into(), "unknown_field", None)]
        );
    }

    #[test]
    fn absent_and_null_are_no_repeat() {
        assert_eq!(parse_optional(None), Ok(None));
        assert_eq!(parse_optional(Some(&Value::Null)), Ok(None));
    }
}
