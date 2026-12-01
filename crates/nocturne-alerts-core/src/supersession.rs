//! `supersedes` (engine-semantics.md §6.5.6): a rule declares the rules it
//! supersedes, and while it is open they are silent. The host owns the
//! relation and the open set; this module alone decides what they silence.

use std::collections::{HashMap, HashSet};

use serde::Deserialize;
use uuid::Uuid;

/// The rule set's `supersedes` relation and the rules with an excursion open,
/// as the host stores them.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct Supersession {
    /// Each rule's declared `supersedes`, keyed by the rule that declares it.
    #[serde(default)]
    pub supersedes: HashMap<Uuid, Vec<Uuid>>,
    /// The rules with an excursion open, active or in hysteresis.
    #[serde(default)]
    pub open: HashSet<Uuid>,
}

impl Supersession {
    /// Whether `rule_id` is silent: an open rule reaches it through the
    /// declared relation and it does not reach that rule back. The rules in
    /// between need not be open. The rules of one cycle never silence each
    /// other, so a cycle the host failed to keep out mutes no alert that was
    /// sent; a rule outside the cycle that reaches it still silences it.
    #[must_use]
    pub fn silent(&self, rule_id: Uuid) -> bool {
        if self.open.is_empty() {
            return false;
        }
        let higher = self.reach(rule_id, |lower| {
            self.supersedes
                .iter()
                .filter(move |(_, lowers)| lowers.contains(&lower))
                .map(|(&h, _)| h)
                .collect()
        });
        if !higher.iter().any(|h| self.open.contains(h)) {
            return false;
        }
        let lower = self.reach(rule_id, |h| {
            self.supersedes.get(&h).cloned().unwrap_or_default()
        });
        higher
            .iter()
            .any(|h| self.open.contains(h) && !lower.contains(h))
    }

    /// The rules reached from `from` along `next`, `from` itself excluded
    /// unless a cycle returns to it.
    fn reach(&self, from: Uuid, next: impl Fn(Uuid) -> Vec<Uuid>) -> HashSet<Uuid> {
        let mut reached = HashSet::new();
        let mut frontier = vec![from];
        while let Some(current) = frontier.pop() {
            for following in next(current) {
                if reached.insert(following) {
                    frontier.push(following);
                }
            }
        }
        reached
    }

    /// The relation of `rules`, each with its own `supersedes`, and no rule
    /// open.
    #[must_use]
    pub fn of<'a>(rules: impl IntoIterator<Item = (Uuid, &'a [Uuid])>) -> Self {
        Supersession {
            supersedes: rules
                .into_iter()
                .filter(|(_, lowers)| !lowers.is_empty())
                .map(|(id, lowers)| (id, lowers.to_vec()))
                .collect(),
            open: HashSet::new(),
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
        }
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
}
