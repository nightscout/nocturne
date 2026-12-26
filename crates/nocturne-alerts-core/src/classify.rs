//! Scope classification for scoped Do Not Disturb (ADR 0004).
//!
//! A rule's scope class (`low`, `high`, `composite` or `undirected`) is
//! derived from the directional leaves of its condition tree, so a scoped
//! `lows`/`highs` mute can decide whether it silences the rule.
//!
//! Directional leaves and their low/high side:
//! - `threshold` and `predicted` by their `operator`: `<` `<=` → low,
//!   `>` `>=` → high (`==` → none)
//! - `glucose_bucket.buckets`   very_low/low → low,  high/very_high → high
//!   (in_range/tight_range → neither; a set leaf can span both)
//! - `glucose_extreme` by its `operator` where it agrees with `of`: `min` with
//!   `<` `<=` → low, `max` with `>` `>=` → high; every other pairing → none
//! - `glucose_count` by the `operator` of its `reading`, as a `threshold`'s;
//!   none when its tally holds at zero
//! - `rate_of_change`, and a `predicted` whose limit names `latest_glucose`, by
//!   their `operator`: they say how glucose moves
//!
//! A mute of one side silences only a rule that needs a level of that side. So
//! a rule that can fire without a low or a high (a fast fall from 250, a signal
//! loss) is `undirected`, whatever stands beside the part that fires it.
//!
//! Containers are unwrapped; everything else is non-directional. A
//! directional leaf under a `not` makes the whole rule `undirected`, since
//! negation flips its clinical meaning.

use rust_decimal::Decimal;
use serde_json::Value;

use crate::enums::{
    CmpOp, CompositeOp, GlucoseBucket, LimitFact, TrendBucket, WindowExtreme, WireEnum,
};
use crate::model::{
    ConditionKind, Container, CurveSelection, Limit, Node, Payload, Tally, parse_payload,
};

/// A rule's low/high classification.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub enum ScopeClass {
    Low,
    High,
    Composite,
    Undirected,
}

impl ScopeClass {
    #[must_use]
    pub fn wire(self) -> &'static str {
        match self {
            ScopeClass::Low => "low",
            ScopeClass::High => "high",
            ScopeClass::Composite => "composite",
            ScopeClass::Undirected => "undirected",
        }
    }
}

/// Classifies a rule from its root `condition_type` + `condition_params`. An
/// unknown type or a body that cannot be evaluated is `Undirected`, so a
/// scoped mute never silences a rule it cannot classify.
#[must_use]
pub fn classify(condition_type: &str, condition_params: &Value) -> ScopeClass {
    let mut acc = Acc::default();
    if let Some(root) = parse(condition_type, condition_params) {
        acc.undirected = !needs_a_level(&root);
        walk(&root, false, &mut acc);
    }
    acc.resolve()
}

/// What the rule has conditions on, whatever its class: an `undirected` rule
/// can alert on a low beside what makes it undirected ("below 70, or a fast
/// fall"), although no mute of lows silences it. A condition under a `not`
/// counts as what it says the other way round: "not above 70" alerts on a low,
/// as "70 or below" does. That side does not count where another condition on
/// the same quantity rules it out: "above 180 and not above 250" is a high alert only.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct AlertsOn {
    pub low: bool,
    pub high: bool,
    pub fall: bool,
    pub rise: bool,
}

impl AlertsOn {
    #[must_use]
    pub fn wire(self) -> Vec<&'static str> {
        [
            (self.low, "low"),
            (self.high, "high"),
            (self.fall, "fall"),
            (self.rise, "rise"),
        ]
        .into_iter()
        .filter_map(|(held, name)| held.then_some(name))
        .collect()
    }

    fn level(side: Option<Side>) -> Self {
        Self {
            low: side == Some(Side::Low),
            high: side == Some(Side::High),
            ..Self::default()
        }
    }

    fn movement(side: Option<Side>) -> Self {
        Self {
            fall: side == Some(Side::Low),
            rise: side == Some(Side::High),
            ..Self::default()
        }
    }

    fn or(self, other: Self) -> Self {
        Self {
            low: self.low || other.low,
            high: self.high || other.high,
            fall: self.fall || other.fall,
            rise: self.rise || other.rise,
        }
    }

    fn without(self, other: Self) -> Self {
        Self {
            low: self.low && !other.low,
            high: self.high && !other.high,
            fall: self.fall && !other.fall,
            rise: self.rise && !other.rise,
        }
    }

    fn and(self, other: Self) -> Self {
        Self {
            low: self.low && other.low,
            high: self.high && other.high,
            fall: self.fall && other.fall,
            rise: self.rise && other.rise,
        }
    }
}

#[must_use]
pub fn alerts_on(condition_type: &str, condition_params: &Value) -> AlertsOn {
    parse(condition_type, condition_params).map_or_else(AlertsOn::default, |root| {
        Part {
            node: &root,
            negated: false,
        }
        .alerts_on(&[])
    })
}

fn parse(condition_type: &str, condition_params: &Value) -> Option<Node> {
    let kind = ConditionKind::from_wire(condition_type)?;
    parse_payload(kind, condition_params).ok().map(Node::from)
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Side {
    Low,
    High,
}

impl Side {
    fn other(self) -> Self {
        match self {
            Self::Low => Self::High,
            Self::High => Self::Low,
        }
    }
}

#[derive(Default)]
struct Acc {
    low: bool,
    high: bool,
    undirected: bool,
}

/// What a leaf compares, where two leaves over the same one can rule out each other's side.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Quantity<'a> {
    Glucose,
    Forecast(CurveSelection<'a>),
    Rate,
    Change(i32),
}

/// The target range that the engine takes a limit in mg/dL against, to tell whether glucose past the
/// limit can still be low or high.
const RANGE_LOW: Decimal = Decimal::from_parts(70, 0, 0, false, 0);
const RANGE_HIGH: Decimal = Decimal::from_parts(180, 0, 0, false, 0);

/// A node of the tree, and whether it is under an odd number of `not`s.
#[derive(Clone, Copy)]
struct Part<'a> {
    node: &'a Node,
    negated: bool,
}

impl<'a> Part<'a> {
    /// `beside`: the parts that must hold whenever this one makes the rule true. They rule out a side
    /// only of a condition under a `not`.
    fn alerts_on(self, beside: &[Self]) -> AlertsOn {
        let all = self.conjuncts();
        if let [only] = all[..] {
            return match only.children() {
                Some(any) => any.into_iter().fold(AlertsOn::default(), |on, part| {
                    on.or(part.alerts_on(beside))
                }),
                None if only.negated => only.sides().without(only.ruled_out_by(beside)),
                None => only.sides(),
            };
        }
        all.iter()
            .enumerate()
            .fold(AlertsOn::default(), |on, (i, part)| {
                let others = all
                    .iter()
                    .enumerate()
                    .filter_map(|(j, other)| (j != i).then_some(*other));
                let beside: Vec<_> = beside.iter().copied().chain(others).collect();
                on.or(part.alerts_on(&beside))
            })
    }

    fn ruled_out_by(self, beside: &[Self]) -> AlertsOn {
        beside
            .iter()
            .fold(self.outside_the_buckets(beside), |out, part| {
                out.or(part.rules_out(self))
            })
    }

    /// The levels that no bucket is on which every bucket leaf that must hold here holds in. "Not very low"
    /// alone leaves room for a low, and beside "not low" it does not.
    fn outside_the_buckets(self, beside: &[Self]) -> AlertsOn {
        if self.quantity() != Some(Quantity::Glucose) {
            return AlertsOn::default();
        }
        let leaves: Vec<_> = beside
            .iter()
            .chain([&self])
            .filter_map(|part| match part.node.payload() {
                Payload::GlucoseBucket(p) => Some((*part, &p.buckets)),
                _ => None,
            })
            .collect();
        let has = |side| {
            GlucoseBucket::ALL.iter().any(|&bucket| {
                bucket_side(bucket) == Some(side)
                    && leaves
                        .iter()
                        .all(|(part, named)| part.buckets(named).any(|held| held == bucket))
            })
        };
        AlertsOn {
            low: !has(Side::Low),
            high: !has(Side::High),
            ..AlertsOn::default()
        }
    }

    /// The parts that must all hold for this one to hold. "Not (a or b)" is "not a and not b".
    fn conjuncts(self) -> Vec<Self> {
        let all = match self.node.payload() {
            Payload::Not(_) => true,
            Payload::Sustained(_) => !self.negated,
            Payload::Composite(p) => (p.operator == CompositeOp::And) != self.negated,
            _ => false,
        };
        match self.children() {
            Some(children) if all => children.into_iter().flat_map(Self::conjuncts).collect(),
            _ => vec![self],
        }
    }

    fn children(self) -> Option<Vec<Self>> {
        let container = self.node.container()?;
        let negated = self.negated != matches!(container, Container::Not(_));
        Some(
            container
                .children()
                .map(|node| Self { node, negated })
                .collect(),
        )
    }

    fn quantity(self) -> Option<Quantity<'a>> {
        match self.node.payload() {
            Payload::Threshold(_) | Payload::GlucoseBucket(_) => Some(Quantity::Glucose),
            Payload::Predicted(p) if !is_relative(self.node) => {
                Some(Quantity::Forecast(p.selection()))
            }
            Payload::RateOfChange(_) | Payload::Trend(_) => Some(Quantity::Rate),
            Payload::GlucoseChange(p) => Some(Quantity::Change(p.window_minutes.get())),
            _ => None,
        }
    }

    /// The sides that the quantity of `leaf` cannot be on while this part holds.
    fn rules_out(self, leaf: Self) -> AlertsOn {
        let quantity = leaf.quantity();
        match self.node.payload() {
            // "Not above 70 for 15 minutes" holds during the first 15 minutes above 70.
            Payload::Sustained(_) => AlertsOn::default(),
            Payload::Composite(_) => self
                .children()
                .unwrap_or_default()
                .into_iter()
                .map(|part| {
                    part.conjuncts()
                        .into_iter()
                        .fold(AlertsOn::default(), |out, part| {
                            out.or(part.rules_out(leaf))
                        })
                })
                .reduce(AlertsOn::and)
                .unwrap_or_default(),
            // The current reading is in the window, so the window's lowest bounds it from below.
            Payload::GlucoseExtreme(p) if quantity == Some(Quantity::Glucose) => {
                let bounds = self.level_past(p.operator, &Limit::Literal(p.value));
                match p.of {
                    WindowExtreme::Min => AlertsOn {
                        low: bounds.low,
                        ..AlertsOn::default()
                    },
                    WindowExtreme::Max => AlertsOn {
                        high: bounds.high,
                        ..AlertsOn::default()
                    },
                }
            }
            // "None below 70" bounds every reading of the window, the current one with them.
            Payload::GlucoseCount(p)
                if quantity == Some(Quantity::Glucose)
                    && holds_at_none(&p.count) != self.negated
                    && holds_at_one(&p.count) == self.negated =>
            {
                Self {
                    negated: true,
                    ..self
                }
                .level_past(p.reading.operator, &Limit::Literal(p.reading.value))
            }
            _ if quantity.is_none() || self.quantity() != quantity => AlertsOn::default(),
            Payload::Threshold(p) => self.level_past(p.operator, &p.value),
            Payload::Predicted(p) if self.reaches_as_far_as(leaf) => {
                self.level_past(p.operator, &p.value)
            }
            Payload::GlucoseBucket(_) => {
                let held = self.sides();
                AlertsOn {
                    low: !held.low,
                    high: !held.high,
                    ..AlertsOn::default()
                }
            }
            Payload::RateOfChange(p) => self.movement_past(p.operator, p.value),
            Payload::GlucoseChange(p) => self.movement_past(p.operator, p.value),
            Payload::Trend(p) if !self.negated && p.bucket != TrendBucket::Unknown => {
                let side = trend_side(p.bucket);
                AlertsOn {
                    fall: side != Some(Side::Low),
                    rise: side != Some(Side::High),
                    ..AlertsOn::default()
                }
            }
            _ => AlertsOn::default(),
        }
    }

    /// Whether this forecast condition says something of each point that `leaf` reads. Under a `not` it
    /// holds for every point up to its horizon. Else one point is enough, which with one horizon still
    /// tells a high from a low: "above 180 within 30 minutes and not above 250 within 30 minutes".
    fn reaches_as_far_as(self, leaf: Self) -> bool {
        match (self.node.payload(), leaf.node.payload()) {
            (Payload::Predicted(own), Payload::Predicted(other)) => {
                let (own, other) = (own.within_minutes.get(), other.within_minutes.get());
                own == other || (self.negated && own > other)
            }
            _ => false,
        }
    }

    /// The levels a comparison with `limit` rules out.
    fn level_past(self, operator: CmpOp, limit: &Limit) -> AlertsOn {
        let (from, to) = match limit {
            Limit::Literal(value) => (*value >= RANGE_LOW, *value <= RANGE_HIGH),
            Limit::Fact(r) if r.fact != LimitFact::LatestGlucose => {
                (r.offset() >= Decimal::ZERO, r.offset() <= Decimal::ZERO)
            }
            Limit::Fact(_) => (false, false),
        };
        let (above, below) = self.bounds(operator);
        AlertsOn {
            low: above && from,
            high: below && to,
            ..AlertsOn::default()
        }
    }

    /// The movements a comparison with `value` rules out.
    fn movement_past(self, operator: CmpOp, value: Decimal) -> AlertsOn {
        let (above, below) = self.bounds(operator);
        AlertsOn {
            fall: above && value >= Decimal::ZERO,
            rise: below && value <= Decimal::ZERO,
            ..AlertsOn::default()
        }
    }

    /// Whether a comparison by `operator` bounds its value from below, and from above.
    fn bounds(self, operator: CmpOp) -> (bool, bool) {
        match self.operator(operator) {
            Some(CmpOp::Gt | CmpOp::Ge) => (true, false),
            Some(CmpOp::Lt | CmpOp::Le) => (false, true),
            Some(CmpOp::Eq) => (true, true),
            None => (false, false),
        }
    }

    /// The sides of a leaf.
    fn sides(self) -> AlertsOn {
        let operator = |operator| self.operator(operator).and_then(operator_side);
        match self.node.payload() {
            Payload::Threshold(p) => AlertsOn::level(operator(p.operator)),
            Payload::RateOfChange(p) => AlertsOn::movement(operator(p.operator)),
            Payload::GlucoseChange(p) => AlertsOn::movement(operator(p.operator)),
            Payload::Trend(p) => AlertsOn::movement(
                trend_side(p.bucket).map(|side| if self.negated { side.other() } else { side }),
            ),
            Payload::Predicted(p) if is_relative(self.node) => {
                AlertsOn::movement(operator(p.operator))
            }
            Payload::Predicted(p) => AlertsOn::level(operator(p.operator)),
            Payload::GlucoseBucket(p) => self
                .buckets(&p.buckets)
                .fold(AlertsOn::default(), |on, bucket| {
                    on.or(AlertsOn::level(bucket_side(bucket)))
                }),
            Payload::GlucoseExtreme(p) => AlertsOn::level(
                self.operator(p.operator)
                    .and_then(|operator| extreme_side(p.of, operator)),
            ),
            // Under a `not`, "no reading below 70" needs one.
            Payload::GlucoseCount(p) if holds_at_none(&p.count) == self.negated => {
                AlertsOn::level(operator_side(p.reading.operator))
            }
            _ => AlertsOn::default(),
        }
    }

    /// The operator a leaf compares with once its `not`s are resolved, `None` for "not equal".
    fn operator(self, operator: CmpOp) -> Option<CmpOp> {
        if !self.negated {
            return Some(operator);
        }
        match operator {
            CmpOp::Lt => Some(CmpOp::Ge),
            CmpOp::Le => Some(CmpOp::Gt),
            CmpOp::Gt => Some(CmpOp::Le),
            CmpOp::Ge => Some(CmpOp::Lt),
            CmpOp::Eq => None,
        }
    }

    /// The buckets a leaf holds in once its `not`s are resolved.
    fn buckets(self, named: &'a [GlucoseBucket]) -> impl Iterator<Item = GlucoseBucket> + 'a {
        GlucoseBucket::ALL
            .iter()
            .copied()
            .filter(move |bucket| named.contains(bucket) != self.negated)
    }
}

impl Acc {
    fn mark(&mut self, side: Option<Side>, under_not: bool) {
        match side {
            None => {}
            Some(_) if under_not => self.undirected = true,
            Some(Side::Low) => self.low = true,
            Some(Side::High) => self.high = true,
        }
    }

    fn resolve(&self) -> ScopeClass {
        match (self.undirected, self.low, self.high) {
            (false, true, false) => ScopeClass::Low,
            (false, false, true) => ScopeClass::High,
            (false, true, true) => ScopeClass::Composite,
            _ => ScopeClass::Undirected,
        }
    }
}

fn walk(node: &Node, under_not: bool, acc: &mut Acc) {
    if let Some(container) = node.container() {
        let under_not = under_not || matches!(container, Container::Not(_));
        for child in container.children() {
            walk(child, under_not, acc);
        }
        return;
    }
    match node.payload() {
        Payload::Threshold(p) => acc.mark(operator_side(p.operator), under_not),
        Payload::RateOfChange(p) => acc.mark(operator_side(p.operator), under_not),
        Payload::Predicted(p) => acc.mark(operator_side(p.operator), under_not),
        Payload::GlucoseBucket(p) => {
            for &bucket in &p.buckets {
                acc.mark(bucket_side(bucket), under_not);
            }
        }
        Payload::GlucoseExtreme(p) => acc.mark(extreme_side(p.of, p.operator), under_not),
        Payload::GlucoseCount(p) if needs_a_level(node) => {
            acc.mark(operator_side(p.reading.operator), under_not);
        }
        _ => {}
    }
}

/// Whether the tally holds with no such reading in the window.
fn holds_at_none(tally: &Tally) -> bool {
    let (Tally::Count(tally) | Tally::Percent(tally)) = tally;
    tally.operator.apply(Decimal::ZERO, tally.value)
}

/// Whether the tally holds with the fewest such readings above none.
fn holds_at_one(tally: &Tally) -> bool {
    match tally {
        Tally::Count(tally) => tally.operator.apply(Decimal::ONE, tally.value),
        // One reading of the longest window is more than a hundredth of a percent of it.
        Tally::Percent(tally) => tally.operator.apply(Decimal::new(1, 2), tally.value),
    }
}

fn is_relative(node: &Node) -> bool {
    node.payload().limit_fact() == Some(LimitFact::LatestGlucose)
}

/// Whether `node` holds only while glucose, read or forecast, is on a low or a
/// high side.
fn needs_a_level(node: &Node) -> bool {
    match node.payload() {
        Payload::Composite(p) if p.operator == CompositeOp::And => {
            p.conditions.iter().any(needs_a_level)
        }
        Payload::Composite(p) => p.conditions.iter().all(needs_a_level),
        Payload::Sustained(p) => needs_a_level(&p.child),
        Payload::Threshold(p) => operator_side(p.operator).is_some(),
        Payload::Predicted(p) => !is_relative(node) && operator_side(p.operator).is_some(),
        Payload::GlucoseBucket(p) => p.buckets.iter().all(|&b| bucket_side(b).is_some()),
        Payload::GlucoseExtreme(p) => extreme_side(p.of, p.operator).is_some(),
        // "None below 70" says there was no low: only a tally that zero fails needs one.
        Payload::GlucoseCount(p) => {
            operator_side(p.reading.operator).is_some() && !holds_at_none(&p.count)
        }
        _ => false,
    }
}

/// A window's lowest reading is a low only when it is compared downward, and its highest a high
/// only when compared upward: `min > 70` and `max < 250` say the window stayed in range.
fn extreme_side(of: WindowExtreme, operator: CmpOp) -> Option<Side> {
    match (of, operator_side(operator)) {
        (WindowExtreme::Min, Some(Side::Low)) => Some(Side::Low),
        (WindowExtreme::Max, Some(Side::High)) => Some(Side::High),
        _ => None,
    }
}

fn operator_side(operator: CmpOp) -> Option<Side> {
    match operator {
        CmpOp::Lt | CmpOp::Le => Some(Side::Low),
        CmpOp::Gt | CmpOp::Ge => Some(Side::High),
        CmpOp::Eq => None,
    }
}

fn trend_side(bucket: TrendBucket) -> Option<Side> {
    match bucket {
        TrendBucket::Falling | TrendBucket::FallingFast => Some(Side::Low),
        TrendBucket::Rising | TrendBucket::RisingFast => Some(Side::High),
        TrendBucket::Flat | TrendBucket::Unknown => None,
    }
}

fn bucket_side(bucket: GlucoseBucket) -> Option<Side> {
    match bucket {
        GlucoseBucket::VeryLow | GlucoseBucket::Low => Some(Side::Low),
        GlucoseBucket::High | GlucoseBucket::VeryHigh => Some(Side::High),
        GlucoseBucket::TightRange | GlucoseBucket::InRange => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    /// `params` as a stored rule body, which names its schema.
    fn class(condition_type: &str, mut params: Value) -> ScopeClass {
        params["schema_version"] = json!(2);
        classify(condition_type, &params)
    }

    fn threshold(operator: &str) -> Value {
        json!({ "type": "threshold", "threshold": { "operator": operator, "value": 70 } })
    }

    fn not(child: Value) -> Value {
        json!({ "type": "not", "not": { "child": child } })
    }

    const SIDES: [(&str, ScopeClass); 5] = [
        ("<", ScopeClass::Low),
        ("<=", ScopeClass::Low),
        (">", ScopeClass::High),
        (">=", ScopeClass::High),
        ("==", ScopeClass::Undirected),
    ];

    #[test]
    fn a_threshold_takes_its_side_from_its_operator() {
        for (operator, side) in SIDES {
            assert_eq!(
                class("threshold", json!({ "operator": operator, "value": 70 })),
                side,
                "{operator}"
            );
        }
    }

    #[test]
    fn a_rate_of_change_is_undirected_whatever_its_sign_and_operator() {
        for (operator, _) in SIDES {
            for value in [-2, 0, 2] {
                assert_eq!(
                    class(
                        "rate_of_change",
                        json!({ "operator": operator, "value": value })
                    ),
                    ScopeClass::Undirected,
                    "{operator} {value}"
                );
            }
        }
    }

    #[test]
    fn a_predicted_takes_its_side_from_its_operator() {
        for (operator, side) in SIDES {
            assert_eq!(
                class(
                    "predicted",
                    json!({ "operator": operator, "value": 70, "within_minutes": 15 })
                ),
                side,
                "{operator}"
            );
        }
    }

    fn predicted_from(fact: &str, operator: &str) -> Value {
        json!({
            "operator": operator,
            "value_from": { "fact": fact, "offset": -30 },
            "within_minutes": 30
        })
    }

    #[test]
    fn a_predicted_against_the_latest_glucose_is_undirected_and_against_a_target_keeps_its_side() {
        for (operator, side) in SIDES {
            assert_eq!(
                class("predicted", predicted_from("latest_glucose", operator)),
                ScopeClass::Undirected,
                "{operator}"
            );
            for target in ["target_low", "target_high"] {
                assert_eq!(
                    class("predicted", predicted_from(target, operator)),
                    side,
                    "{operator} {target}"
                );
            }
        }
    }

    fn composite(operator: &str, conditions: Vec<Value>) -> Value {
        json!({ "operator": operator, "conditions": conditions })
    }

    fn relative(operator: &str) -> Value {
        json!({ "type": "predicted", "predicted": predicted_from("latest_glucose", operator) })
    }

    fn rate(operator: &str) -> Value {
        json!({ "type": "rate_of_change", "rate_of_change": { "operator": operator, "value": -2 } })
    }

    fn change(operator: &str) -> Value {
        json!({ "type": "glucose_change", "glucose_change": { "operator": operator, "value": -30, "window_minutes": 15 } })
    }

    const MOVEMENTS: [fn(&str) -> Value; 3] = [relative, rate, change];

    /// The rule can fire on the movement alone, at any glucose, so no mute of one side takes it.
    #[test]
    fn a_movement_that_can_fire_alone_makes_the_rule_undirected() {
        let iob = json!({ "type": "iob", "iob": { "operator": ">", "value": 1 } });
        let falling =
            json!({ "type": "rate_of_change", "rate_of_change": { "operator": "<", "value": -2 } });
        let in_range_or = |level: &str| {
            let bucket = if level == "<" { "low" } else { "high" };
            json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": ["in_range", bucket] } })
        };
        let either = |a: Value, b: Value| json!({ "type": "composite", "composite": composite("or", vec![a, b]) });
        for level in ["<", ">"] {
            for movement in MOVEMENTS.iter().flat_map(|leaf| ["<", ">", "=="].map(leaf)) {
                for params in [
                    composite("or", vec![threshold(level), movement.clone()]),
                    composite("and", vec![falling.clone(), movement.clone()]),
                    composite("and", vec![not(threshold(level)), movement.clone()]),
                    composite(
                        "and",
                        vec![either(threshold(level), iob.clone()), movement.clone()],
                    ),
                    composite("and", vec![relative(level), movement.clone()]),
                    composite("and", vec![threshold("=="), movement.clone()]),
                    composite("and", vec![in_range_or(level), movement.clone()]),
                    composite("and", vec![extreme_leaf("min", ">"), movement.clone()]),
                    composite(
                        "and",
                        vec![iob.clone(), either(threshold(level), movement.clone())],
                    ),
                ] {
                    assert_eq!(
                        class("composite", params.clone()),
                        ScopeClass::Undirected,
                        "{params}"
                    );
                }
            }
        }
    }

    #[test]
    fn a_part_that_can_fire_without_a_level_makes_the_rule_undirected() {
        let part = |kind: &str, body: Value| json!({ "type": kind, kind: body });
        let parts = [
            part("signal_loss", json!({ "timeout_minutes": 20 })),
            part("trend", json!({ "bucket": "falling_fast" })),
            part("iob", json!({ "operator": ">", "value": 1 })),
            part("reservoir", json!({ "operator": "<", "value": 10 })),
            part("eventual_glucose", json!({ "operator": "<", "value": 80 })),
            part("pump_suspended", json!({ "is_active": true })),
            part("glucose_bucket", json!({ "buckets": ["in_range"] })),
            threshold("=="),
            extreme_leaf("min", ">"),
        ];
        for (level, side) in [("<", ScopeClass::Low), (">", ScopeClass::High)] {
            for part in &parts {
                let beside = composite("or", vec![threshold(level), part.clone()]);
                assert_eq!(
                    class("composite", beside.clone()),
                    ScopeClass::Undirected,
                    "{beside}"
                );
                let needed = composite("and", vec![threshold(level), part.clone()]);
                assert_eq!(class("composite", needed.clone()), side, "{needed}");
                let inner = json!({ "type": "composite", "composite": beside });
                let needed = composite("and", vec![threshold(level), inner]);
                assert_eq!(class("composite", needed.clone()), side, "{needed}");
            }
            let wide = if level == "<" { "low" } else { "high" };
            assert_eq!(
                class("glucose_bucket", json!({ "buckets": ["in_range", wide] })),
                ScopeClass::Undirected
            );
        }
    }

    #[test]
    fn a_rule_alerts_on_what_its_conditions_name_whatever_its_class() {
        let or = |conditions: Vec<Value>| composite("or", conditions);
        let and = |conditions: Vec<Value>| json!({ "type": "composite", "composite": composite("and", conditions) });
        let trend = |bucket: &str| json!({ "type": "trend", "trend": { "bucket": bucket } });
        let cases: [(Value, &[&str]); 16] = [
            (or(vec![threshold("<")]), &["low"]),
            (or(vec![threshold(">")]), &["high"]),
            (or(vec![threshold("==")]), &[]),
            (or(vec![threshold("<"), threshold(">")]), &["low", "high"]),
            (or(vec![threshold("<"), change("<")]), &["low", "fall"]),
            (or(vec![threshold(">"), rate("<")]), &["high", "fall"]),
            (or(vec![rate("<")]), &["fall"]),
            (or(vec![rate(">")]), &["rise"]),
            (or(vec![relative("<")]), &["fall"]),
            (or(vec![trend("falling")]), &["fall"]),
            (or(vec![trend("falling_fast")]), &["fall"]),
            (or(vec![trend("rising"), trend("rising_fast")]), &["rise"]),
            (or(vec![trend("flat")]), &[]),
            (
                or(vec![and(vec![threshold(">"), rate("<")])]),
                &["high", "fall"],
            ),
            (
                or(vec![and(vec![threshold(">"), change("<")])]),
                &["high", "fall"],
            ),
            (
                or(vec![and(vec![threshold("<"), relative("<")])]),
                &["low", "fall"],
            ),
        ];
        for (mut params, expected) in cases {
            params["schema_version"] = json!(2);
            assert_eq!(alerts_on("composite", &params).wire(), expected, "{params}");
        }
        assert_eq!(alerts_on("teleport", &json!({})), AlertsOn::default());
    }

    /// "Not above 70" is "70 or below", so a low fires it.
    #[test]
    fn a_condition_under_a_not_alerts_on_what_it_says_the_other_way_round() {
        let sustained = |child: Value| json!({ "type": "sustained", "sustained": { "minutes": 5, "child": child } });
        let trend = |bucket: &str| json!({ "type": "trend", "trend": { "bucket": bucket } });
        let buckets = |buckets: &[&str]| json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": buckets } });
        let low_readings = |tally: &str, value: u32| {
            json!({ "type": "glucose_count", "glucose_count": {
                "reading": { "operator": "<", "value": 70 },
                "window_minutes": 30,
                "count": { "operator": tally, "value": value }
            } })
        };
        let cases: [(Value, &[&str]); 26] = [
            (threshold(">"), &["low"]),
            (threshold(">="), &["low"]),
            (threshold("<"), &["high"]),
            (threshold("<="), &["high"]),
            (threshold("=="), &[]),
            (sustained(threshold(">")), &["low"]),
            (sustained(not(threshold(">"))), &["high"]),
            (not(threshold(">")), &["high"]),
            (not(threshold("<")), &["low"]),
            (not(not(threshold(">"))), &["low"]),
            (rate(">"), &["fall"]),
            (rate("<"), &["rise"]),
            (relative(">"), &["fall"]),
            (change("<"), &["rise"]),
            (change(">"), &["fall"]),
            (trend("rising_fast"), &["fall"]),
            (trend("falling"), &["rise"]),
            (trend("flat"), &[]),
            (buckets(&["low", "very_low"]), &["high"]),
            (
                buckets(&["tight_range", "in_range", "high", "very_high"]),
                &["low"],
            ),
            (buckets(&["tight_range", "in_range"]), &["low", "high"]),
            (extreme_leaf("min", ">"), &["low"]),
            (extreme_leaf("max", "<"), &["high"]),
            (extreme_leaf("min", "<"), &[]),
            (low_readings("<", 1), &["low"]),
            (low_readings(">=", 3), &[]),
        ];
        for (child, expected) in cases {
            let params = json!({ "schema_version": 2, "child": child });
            assert_eq!(alerts_on("not", &params).wire(), expected, "not {child}");
            assert_eq!(
                classify("not", &params),
                ScopeClass::Undirected,
                "not {child}"
            );
        }
    }

    /// Counting "above 180 and not above 250" as a low alert would hide that no low alert is on.
    #[test]
    fn a_condition_under_a_not_does_not_count_where_the_rest_of_the_rule_leaves_no_room_for_it() {
        let group = |operator: &str, conditions: Vec<Value>| json!({ "type": "composite", "composite": composite(operator, conditions) });
        let sustained = |child: Value| json!({ "type": "sustained", "sustained": { "minutes": 5, "child": child } });
        let trend = |bucket: &str| json!({ "type": "trend", "trend": { "bucket": bucket } });
        let bucket = |bucket: &str| json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": [bucket] } });
        let iob = json!({ "type": "iob", "iob": { "operator": ">", "value": 1 } });
        let glucose = |operator: &str, value: i64| json!({ "type": "threshold", "threshold": { "operator": operator, "value": value } });
        let target = |operator: &str, fact: &str, offset: i64| json!({ "type": "threshold", "threshold": { "operator": operator, "value_from": { "fact": fact, "offset": offset } } });
        let forecast = |operator: &str, value: i64| json!({ "type": "predicted", "predicted": { "operator": operator, "value": value, "within_minutes": 30 } });
        let extreme = |of: &str, operator: &str, value: i64| json!({ "type": "glucose_extreme", "glucose_extreme": { "of": of, "operator": operator, "value": value, "window_minutes": 60 } });
        let rate = |operator: &str, value: i64| json!({ "type": "rate_of_change", "rate_of_change": { "operator": operator, "value": value } });
        let change = |operator: &str, value: i64, window: i64| json!({ "type": "glucose_change", "glucose_change": { "operator": operator, "value": value, "window_minutes": window } });
        let forecast_within = |operator: &str, value: i64, minutes: i64| json!({ "type": "predicted", "predicted": { "operator": operator, "value": value, "within_minutes": minutes } });
        let tally = |kind: &str, operator: &str, value: i64| json!({ "type": "glucose_count", "glucose_count": { "reading": { "operator": "<", "value": 70 }, "window_minutes": 120, kind: { "operator": operator, "value": value } } });
        let and = |a: &Value, b: Value| group("and", vec![a.clone(), b]);
        let (high, not_high, low, not_low) = (
            glucose(">", 180),
            not(glucose(">", 250)),
            glucose("<", 70),
            not(glucose("<", 54)),
        );
        let not_above_70 = not(glucose(">", 70));
        let cases: Vec<(Value, &[&str])> = vec![
            (
                group("and", vec![high.clone(), not_high.clone()]),
                &["high"],
            ),
            (group("and", vec![low.clone(), not_low.clone()]), &["low"]),
            (
                group("and", vec![bucket("high"), not(bucket("very_high"))]),
                &["high"],
            ),
            (
                group("and", vec![sustained(high.clone()), not_high.clone()]),
                &["high"],
            ),
            (
                group(
                    "and",
                    vec![
                        group("and", vec![high.clone(), iob.clone()]),
                        not_high.clone(),
                    ],
                ),
                &["high"],
            ),
            (
                group(
                    "and",
                    vec![
                        high.clone(),
                        group("or", vec![not_high.clone(), iob.clone()]),
                    ],
                ),
                &["high"],
            ),
            (
                group(
                    "and",
                    vec![
                        group("or", vec![high.clone(), bucket("high")]),
                        not_high.clone(),
                    ],
                ),
                &["high"],
            ),
            (
                group("and", vec![trend("falling"), not(trend("falling_fast"))]),
                &["fall"],
            ),
            // In range.
            (and(&not(glucose(">", 180)), not(glucose("<", 70))), &[]),
            (not(group("or", vec![high.clone(), low.clone()])), &[]),
            (
                and(
                    &not(glucose(">", 140)),
                    json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": ["in_range", "tight_range"] } }),
                ),
                &[],
            ),
            (
                and(
                    &not(glucose(">", 180)),
                    not(
                        json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": ["low", "very_low"] } }),
                    ),
                ),
                &[],
            ),
            (and(&not(glucose(">", 180)), extreme("min", ">", 70)), &[]),
            (and(&not(glucose("<", 70)), extreme("max", "<", 180)), &[]),
            (and(&not(glucose(">", 180)), glucose("==", 120)), &[]),
            (
                and(
                    &not(target(">", "target_high", 0)),
                    not(target("<", "target_low", 0)),
                ),
                &[],
            ),
            (
                group(
                    "and",
                    vec![
                        not(bucket("low")),
                        not(bucket("very_low")),
                        not(glucose(">", 180)),
                    ],
                ),
                &[],
            ),
            (
                not(group(
                    "or",
                    ["very_low", "low", "high", "very_high"]
                        .map(bucket)
                        .to_vec(),
                )),
                &[],
            ),
            (and(&not(glucose(">", 140)), tally("count", "==", 0)), &[]),
            (and(&not(glucose(">", 140)), tally("percent", "<=", 0)), &[]),
            (
                and(&not(glucose(">", 140)), not(tally("count", ">=", 1))),
                &[],
            ),
            (and(&not(forecast(">", 180)), not(forecast("<", 70))), &[]),
            // The other condition leaves room: its limit is low itself, or it is on another quantity.
            (and(&not_above_70, glucose(">", 54)), &["low", "high"]),
            (and(&not_above_70, not(glucose("<", 54))), &["low"]),
            (
                and(&not_above_70, target(">", "target_low", -20)),
                &["low", "high"],
            ),
            (
                and(&not_above_70, extreme("max", ">", 180)),
                &["low", "high"],
            ),
            (and(&not_above_70, extreme("min", ">", 54)), &["low"]),
            (and(&not_above_70, forecast(">", 180)), &["low", "high"]),
            (and(&not(forecast(">", 70)), high.clone()), &["low", "high"]),
            (and(&not(forecast(">", 250)), forecast(">", 180)), &["high"]),
            (
                and(
                    &not(forecast_within(">", 70, 15)),
                    forecast_within(">", 100, 60),
                ),
                &["low", "high"],
            ),
            (
                and(
                    &not(forecast_within(">", 180, 60)),
                    not(forecast_within("<", 70, 15)),
                ),
                &["low"],
            ),
            (
                and(&not(bucket("very_low")), not(glucose(">", 180))),
                &["low"],
            ),
            (
                and(&not(glucose(">", 140)), tally("count", "<=", 1)),
                &["low"],
            ),
            (and(&not_above_70, not(tally("count", "<", 3))), &["low"]),
            (and(&not(rate("<", -5)), rate("<", -2)), &["fall"]),
            (and(&not(rate(">", 5)), rate(">", 2)), &["rise"]),
            (and(&not(rate("<", -5)), trend("falling_fast")), &["fall"]),
            (and(&not(rate(">", 5)), trend("flat")), &[]),
            (
                and(&not(change("<", -60, 15)), change("<", -30, 15)),
                &["fall"],
            ),
            (
                and(&not(change("<", -60, 60)), change("<", -30, 15)),
                &["fall", "rise"],
            ),
            // There is room for a low.
            (group("and", vec![iob.clone(), not_high.clone()]), &["low"]),
            (group("and", vec![low.clone(), not_high.clone()]), &["low"]),
            (
                group("or", vec![high.clone(), not_high.clone()]),
                &["low", "high"],
            ),
            (
                not(group("and", vec![high.clone(), low.clone()])),
                &["low", "high"],
            ),
            (
                group(
                    "and",
                    vec![group("or", vec![high.clone(), iob]), not_high.clone()],
                ),
                &["low", "high"],
            ),
            (
                group("and", vec![not(sustained(low.clone())), not_high.clone()]),
                &["low", "high"],
            ),
            (
                group("and", vec![trend("rising"), not_high]),
                &["low", "rise"],
            ),
        ];
        for (node, expected) in cases {
            let params = json!({
                "schema_version": 2,
                "operator": "and",
                "conditions": [node]
            });
            assert_eq!(alerts_on("composite", &params).wire(), expected, "{params}");
        }
    }

    #[test]
    fn a_count_that_holds_with_no_such_reading_is_no_level() {
        for tally in ["count", "percent"] {
            for (operator, value, needs_a_reading) in [
                ("<", 1, false),
                ("<=", 0, false),
                ("==", 0, false),
                (">=", 0, false),
                (">", 0, true),
                (">=", 1, true),
                ("==", 1, true),
            ] {
                let low_readings = json!({
                    "reading": { "operator": "<", "value": 70 },
                    "window_minutes": 60,
                    tally: { "operator": operator, "value": value }
                });
                let params = composite(
                    "and",
                    vec![
                        json!({ "type": "glucose_count", "glucose_count": low_readings }),
                        relative("<"),
                    ],
                );
                let expected = if needs_a_reading {
                    ScopeClass::Low
                } else {
                    ScopeClass::Undirected
                };
                assert_eq!(class("composite", params.clone()), expected, "{params}");
                let mut stored = params;
                stored["schema_version"] = json!(2);
                let on = alerts_on("composite", &stored);
                assert_eq!(on.low, needs_a_reading, "{stored}");
            }
        }
    }

    #[test]
    fn a_movement_beside_a_level_the_rule_needs_takes_its_side_and_a_glucose_change_has_none() {
        let sustained = |child: Value| json!({ "type": "sustained", "sustained": { "minutes": 5, "child": child } });
        for (level, forecast, expected) in [
            ("<", "<", ScopeClass::Low),
            (">", ">", ScopeClass::High),
            (">", "<", ScopeClass::Composite),
            ("<", ">", ScopeClass::Composite),
        ] {
            let (bucket, of) = if level == "<" {
                ("low", "min")
            } else {
                ("high", "max")
            };
            for guard in [
                threshold(level),
                sustained(threshold(level)),
                json!({ "type": "predicted", "predicted": predicted_from("target_low", level) }),
                json!({ "type": "glucose_bucket", "glucose_bucket": { "buckets": [bucket] } }),
                extreme_leaf(of, level),
                json!({ "type": "glucose_count", "glucose_count": count(level) }),
                json!({ "type": "composite", "composite": composite("and", vec![
                    threshold(level),
                    json!({ "type": "iob", "iob": { "operator": ">", "value": 1 } }),
                ]) }),
                json!({ "type": "composite", "composite": composite("or", vec![
                    threshold(level),
                    extreme_leaf(of, level),
                ]) }),
            ] {
                for (movement, expected) in [
                    (relative(forecast), expected),
                    (rate(forecast), expected),
                    (
                        change(forecast),
                        if level == "<" {
                            ScopeClass::Low
                        } else {
                            ScopeClass::High
                        },
                    ),
                ] {
                    for leaf in [movement.clone(), sustained(movement)] {
                        let params = composite("and", vec![guard.clone(), leaf]);
                        assert_eq!(class("composite", params.clone()), expected, "{params}");
                    }
                }
            }
        }
    }

    #[test]
    fn a_directed_operator_under_not_is_undirected_and_an_equality_taints_nothing() {
        for (operator, side) in SIDES {
            let negated = class("not", json!({ "child": threshold(operator) }));
            assert_eq!(negated, ScopeClass::Undirected, "not {operator}");
            let beside_a_low = class(
                "composite",
                json!({ "operator": "and", "conditions": [threshold("<"), not(threshold(operator))] }),
            );
            let expected = if side == ScopeClass::Undirected {
                ScopeClass::Low
            } else {
                ScopeClass::Undirected
            };
            assert_eq!(beside_a_low, expected, "low and not {operator}");
        }
    }

    fn extreme(of: &str, operator: &str) -> Value {
        json!({ "of": of, "operator": operator, "value": 70, "window_minutes": 30 })
    }

    fn extreme_leaf(of: &str, operator: &str) -> Value {
        json!({ "type": "glucose_extreme", "glucose_extreme": extreme(of, operator) })
    }

    fn count(operator: &str) -> Value {
        json!({
            "reading": { "operator": operator, "value": 70 },
            "window_minutes": 30,
            "count": { "operator": ">=", "value": 3 }
        })
    }

    #[test]
    fn a_glucose_extreme_is_directed_only_where_its_end_and_operator_point_the_same_way() {
        let cases = [
            ("min", "<", ScopeClass::Low),
            ("min", "<=", ScopeClass::Low),
            ("max", ">", ScopeClass::High),
            ("max", ">=", ScopeClass::High),
            ("min", ">", ScopeClass::Undirected),
            ("min", ">=", ScopeClass::Undirected),
            ("max", "<", ScopeClass::Undirected),
            ("max", "<=", ScopeClass::Undirected),
            ("min", "==", ScopeClass::Undirected),
            ("max", "==", ScopeClass::Undirected),
        ];
        for (of, operator, side) in cases {
            assert_eq!(
                class("glucose_extreme", extreme(of, operator)),
                side,
                "{of} {operator}"
            );
        }
    }

    #[test]
    fn a_glucose_count_takes_its_side_from_its_reading_whatever_it_tallies() {
        for (operator, side) in SIDES {
            assert_eq!(class("glucose_count", count(operator)), side, "{operator}");
            let by_percent = json!({
                "reading": { "operator": operator, "value": 70 },
                "window_minutes": 30,
                "percent": { "operator": ">=", "value": 50 }
            });
            assert_eq!(
                class("glucose_count", by_percent),
                side,
                "percent of {operator}"
            );
        }
    }

    #[test]
    fn a_glucose_change_is_undirected_whatever_its_sign_and_operator() {
        for (operator, _) in SIDES {
            for value in [-30, 0, 30] {
                let params = json!({ "operator": operator, "value": value, "window_minutes": 15 });
                assert_eq!(
                    class("glucose_change", params),
                    ScopeClass::Undirected,
                    "{operator} {value}"
                );
            }
        }
    }

    #[test]
    fn a_directed_windowed_leaf_under_not_is_undirected() {
        assert_eq!(
            class("not", json!({ "child": extreme_leaf("min", "<") })),
            ScopeClass::Undirected
        );
        let negated_count = json!({ "type": "glucose_count", "glucose_count": count(">") });
        assert_eq!(
            class("not", json!({ "child": negated_count })),
            ScopeClass::Undirected
        );
    }

    #[test]
    fn a_windowed_leaf_keeps_the_side_of_a_threshold_beside_it_and_makes_a_composite_of_the_other()
    {
        let same = json!({
            "operator": "and",
            "conditions": [threshold("<"), extreme_leaf("min", "<")]
        });
        assert_eq!(class("composite", same), ScopeClass::Low);
        let opposite = json!({
            "operator": "or",
            "conditions": [threshold("<"), extreme_leaf("max", ">")]
        });
        assert_eq!(class("composite", opposite), ScopeClass::Composite);
    }

    #[test]
    fn a_body_that_names_no_schema_is_undirected() {
        assert_eq!(
            classify("threshold", &json!({ "operator": "<", "value": 70 })),
            ScopeClass::Undirected
        );
    }

    #[test]
    fn glucose_bucket_low_side_is_low() {
        assert_eq!(
            class("glucose_bucket", json!({"buckets":["very_low","low"]})),
            ScopeClass::Low
        );
    }

    #[test]
    fn glucose_bucket_high_side_is_high() {
        assert_eq!(
            class("glucose_bucket", json!({"buckets":["high","very_high"]})),
            ScopeClass::High
        );
    }

    #[test]
    fn glucose_bucket_spanning_both_is_composite() {
        assert_eq!(
            class(
                "glucose_bucket",
                json!({"buckets":["very_low","very_high"]})
            ),
            ScopeClass::Composite
        );
    }

    #[test]
    fn glucose_bucket_in_range_only_is_undirected() {
        assert_eq!(
            class(
                "glucose_bucket",
                json!({"buckets":["tight_range","in_range"]})
            ),
            ScopeClass::Undirected
        );
    }

    #[test]
    fn signal_loss_is_undirected() {
        assert_eq!(
            class("signal_loss", json!({"timeout_minutes":20})),
            ScopeClass::Undirected
        );
    }

    #[test]
    fn unknown_type_is_undirected() {
        assert_eq!(class("teleport", json!({})), ScopeClass::Undirected);
    }

    #[test]
    fn composite_low_and_nondirectional_is_low() {
        // The common real shape: "low AND IOB-low AND dropping" is a LOW rule.
        let params = json!({
            "operator": "and",
            "conditions": [
                threshold("<"),
                { "type": "iob", "iob": { "operator": "<", "value": 1 } },
                { "type": "rate_of_change", "rate_of_change": { "operator": "<=", "value": -1 } },
            ]
        });
        assert_eq!(class("composite", params), ScopeClass::Low);
    }

    #[test]
    fn composite_mixed_directions_is_composite() {
        let params = json!({
            "operator": "or",
            "conditions": [threshold("<"), threshold(">")]
        });
        assert_eq!(class("composite", params), ScopeClass::Composite);
    }

    #[test]
    fn not_directional_is_undirected() {
        let params = json!({ "child": threshold(">") });
        assert_eq!(class("not", params), ScopeClass::Undirected);
    }

    #[test]
    fn composite_with_a_negated_directional_leaf_is_undirected() {
        // A low leaf is present, but a directional leaf under NOT taints the whole rule.
        let params = json!({
            "operator": "and",
            "conditions": [threshold("<"), not(threshold(">"))]
        });
        assert_eq!(class("composite", params), ScopeClass::Undirected);
    }

    #[test]
    fn sustained_passes_through_to_child_direction() {
        let params = json!({ "minutes": 15, "child": threshold("<") });
        assert_eq!(class("sustained", params), ScopeClass::Low);
    }

    #[test]
    fn composite_sustained_threshold_is_low() {
        // sustained nested inside a composite still passes its child's direction up.
        let params = json!({
            "operator": "and",
            "conditions": [{ "type": "sustained", "sustained": { "minutes": 15, "child": threshold("<") } }]
        });
        assert_eq!(class("composite", params), ScopeClass::Low);
    }

    #[test]
    fn double_not_directional_is_undirected() {
        // Double negation still taints — conservative, not clever.
        let params = json!({ "child": not(threshold("<")) });
        assert_eq!(class("not", params), ScopeClass::Undirected);
    }
}
