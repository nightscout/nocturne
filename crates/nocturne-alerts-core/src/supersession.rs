//! `supersedes` (engine-semantics.md §6.5.6): a rule declares the rules it
//! supersedes, and while it is open they are silent. The host owns the
//! relation, the severities and the open set; this module alone decides what
//! they silence.

use std::collections::hash_map::Entry;
use std::collections::{HashMap, HashSet, VecDeque};

use serde::Deserialize;
use uuid::Uuid;

use crate::engine::Rule;

/// How severe a rule is, least first.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Severity {
    Info,
    Warning,
    Critical,
}

impl Severity {
    pub(crate) fn name(self) -> &'static str {
        match self {
            Severity::Info => "info",
            Severity::Warning => "warning",
            Severity::Critical => "critical",
        }
    }
}

/// The rule set's `supersedes` relation and the rules with an excursion open,
/// as the host stores them.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct Supersession {
    /// Each rule's declared `supersedes`, keyed by the rule that declares it.
    #[serde(default)]
    pub supersedes: HashMap<Uuid, Vec<Uuid>>,
    /// Each rule's severity. A rule without one is compared with none.
    #[serde(default)]
    pub severities: HashMap<Uuid, Severity>,
    /// The rules with an excursion open, active or in hysteresis.
    #[serde(default)]
    pub open: HashSet<Uuid>,
    /// The rules of `open` whose alert Do Not Disturb kept from being sent.
    #[serde(default)]
    pub muted: HashSet<Uuid>,
}

impl Supersession {
    /// Whether `rule_id` is silent ([`Self::superseded_by`]).
    #[must_use]
    pub fn silent(&self, rule_id: Uuid) -> bool {
        self.superseded_by(rule_id).is_some()
    }

    /// The open rule that silences `rule_id`, or `None` when nothing does. It
    /// reaches `rule_id` through the declared relation, `rule_id` does not
    /// reach it back, it is not less severe and it is not muted. The rules in
    /// between need not be open, and their severity is not read. The rules of
    /// one cycle never silence each other, so a cycle the host failed to keep
    /// out mutes no alert that was sent; a rule outside the cycle that reaches
    /// it still silences it. Of several, the one the fewest steps away, then
    /// the most severe, then the lowest id.
    #[must_use]
    pub fn superseded_by(&self, rule_id: Uuid) -> Option<Uuid> {
        if self.open.is_empty() {
            return None;
        }
        let higher = self.reach(rule_id, |lower| {
            self.supersedes
                .iter()
                .filter(move |(_, lowers)| lowers.contains(&lower))
                .map(|(&h, _)| h)
                .collect()
        });
        if !higher.keys().any(|h| self.open.contains(h)) {
            return None;
        }
        let lower = self.reach(rule_id, |h| {
            self.supersedes.get(&h).cloned().unwrap_or_default()
        });
        higher
            .into_iter()
            .filter(|(h, _)| {
                self.open.contains(h)
                    && !self.muted.contains(h)
                    && !lower.contains_key(h)
                    && !self.less_severe(*h, rule_id)
            })
            .min_by_key(|&(h, steps)| (steps, std::cmp::Reverse(self.severities.get(&h)), h))
            .map(|(h, _)| h)
    }

    fn less_severe(&self, rule: Uuid, than: Uuid) -> bool {
        matches!(
            (self.severities.get(&rule), self.severities.get(&than)),
            (Some(rule), Some(than)) if rule < than
        )
    }

    /// The rules reached from `from` along `next`, `from` itself excluded
    /// unless a cycle returns to it, each with the fewest steps to it.
    fn reach(&self, from: Uuid, next: impl Fn(Uuid) -> Vec<Uuid>) -> HashMap<Uuid, usize> {
        let mut reached = HashMap::new();
        let mut frontier = VecDeque::from([(from, 0_usize)]);
        while let Some((current, steps)) = frontier.pop_front() {
            let steps = steps.saturating_add(1);
            for following in next(current) {
                if let Entry::Vacant(unseen) = reached.entry(following) {
                    unseen.insert(steps);
                    frontier.push_back((following, steps));
                }
            }
        }
        reached
    }

    /// The relation and the severities of `rules`, and no rule open.
    #[must_use]
    pub fn of(rules: &[Rule]) -> Self {
        Supersession {
            supersedes: rules
                .iter()
                .filter(|r| !r.supersedes.is_empty())
                .map(|r| (r.id, r.supersedes.clone()))
                .collect(),
            severities: rules
                .iter()
                .filter_map(|r| Some((r.id, r.severity?)))
                .collect(),
            ..Supersession::default()
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn id(n: u128) -> Uuid {
        Uuid::from_u128(n)
    }

    fn relation(edges: &[(u128, &[u128])], open: &[u128]) -> Supersession {
        Supersession {
            supersedes: edges
                .iter()
                .map(|&(h, ls)| (id(h), ls.iter().map(|&l| id(l)).collect()))
                .collect(),
            open: open.iter().map(|&o| id(o)).collect(),
            ..Supersession::default()
        }
    }

    fn with_severities(mut s: Supersession, severities: &[(u128, Severity)]) -> Supersession {
        s.severities = severities.iter().map(|&(r, s)| (id(r), s)).collect();
        s
    }

    #[test]
    fn an_open_rule_silences_what_it_supersedes() {
        let s = relation(&[(1, &[2])], &[1]);
        assert!(s.silent(id(2)));
        assert!(!s.silent(id(1)));
    }

    #[test]
    fn a_closed_rule_silences_nothing() {
        assert!(!relation(&[(1, &[2])], &[2]).silent(id(2)));
    }

    #[test]
    fn silence_reaches_through_rules_that_are_not_open() {
        let s = relation(&[(1, &[2]), (2, &[3])], &[1]);
        assert!(s.silent(id(3)));
    }

    #[test]
    fn the_rules_of_a_cycle_never_silence_each_other() {
        let one_open = relation(&[(1, &[2]), (2, &[1])], &[1]);
        assert!(!one_open.silent(id(1)));
        assert!(!one_open.silent(id(2)));
        let both_open = relation(&[(1, &[2]), (2, &[1])], &[1, 2]);
        assert!(!both_open.silent(id(1)));
        assert!(!both_open.silent(id(2)));
    }

    #[test]
    fn an_open_rule_outside_a_cycle_silences_the_cycle() {
        let s = relation(&[(1, &[2]), (2, &[3]), (3, &[1]), (9, &[1])], &[9, 1]);
        assert!(s.silent(id(1)));
        assert!(s.silent(id(2)));
        assert!(s.silent(id(3)));
        assert!(!s.silent(id(9)));
    }

    #[test]
    fn a_less_severe_rule_silences_nothing_more_severe() {
        use Severity::{Critical, Info, Warning};
        for (higher, lower, silent) in [
            (Warning, Critical, false),
            (Info, Critical, false),
            (Info, Warning, false),
            (Critical, Critical, true),
            (Warning, Warning, true),
            (Critical, Info, true),
        ] {
            let s = with_severities(relation(&[(1, &[2])], &[1]), &[(1, higher), (2, lower)]);
            assert_eq!(s.silent(id(2)), silent, "{higher:?} over {lower:?}");
        }
    }

    #[test]
    fn the_severity_compared_is_the_open_rules_whatever_lies_between() {
        use Severity::{Critical, Warning};
        let severities = [(1, Critical), (2, Warning), (3, Critical)];
        let chain =
            |open: &[u128]| with_severities(relation(&[(1, &[2]), (2, &[3])], open), &severities);
        assert_eq!(chain(&[1]).superseded_by(id(3)), Some(id(1)));
        assert_eq!(chain(&[2]).superseded_by(id(3)), None);
        assert_eq!(chain(&[1, 2]).superseded_by(id(3)), Some(id(1)));
    }

    #[test]
    fn a_rule_without_a_severity_is_not_compared() {
        let lower_only = with_severities(relation(&[(1, &[2])], &[1]), &[(2, Severity::Critical)]);
        assert!(lower_only.silent(id(2)));
        let higher_only = with_severities(relation(&[(1, &[2])], &[1]), &[(1, Severity::Info)]);
        assert!(higher_only.silent(id(2)));
    }

    #[test]
    fn a_muted_rule_silences_nothing() {
        let mut s = relation(&[(1, &[2]), (9, &[2])], &[1]);
        s.muted = HashSet::from([id(1)]);
        assert!(!s.silent(id(2)));
        s.open.insert(id(9));
        assert_eq!(s.superseded_by(id(2)), Some(id(9)));
    }

    #[test]
    fn of_several_the_nearest_is_named_then_the_most_severe_then_the_lowest_id() {
        use Severity::{Critical, Warning};
        let near = relation(&[(1, &[2]), (2, &[3])], &[1, 2]);
        assert_eq!(near.superseded_by(id(3)), Some(id(2)));
        let both = || relation(&[(1, &[3]), (2, &[3])], &[1, 2]);
        assert_eq!(both().superseded_by(id(3)), Some(id(1)));
        let severe = with_severities(both(), &[(1, Warning), (2, Critical), (3, Warning)]);
        assert_eq!(severe.superseded_by(id(3)), Some(id(2)));
    }
}
