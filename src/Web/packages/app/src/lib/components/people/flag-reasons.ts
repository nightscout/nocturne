import {
  FlagRuleSource,
  NotificationUrgency,
  TenantOverviewAttentionKind,
  type TenantOverviewAttention,
  type TenantOverviewRuleReason,
} from "@nocturne/api-client";

/** A rule a person met, with the level its owner gave it. */
export interface FlagReason {
  rule: TenantOverviewRuleReason;
  level: NotificationUrgency | undefined;
}

/** One fact of a row's summary: every rule of the same fact, period, comparison and value, held by any owner. */
export interface FlagFact {
  key: string;
  rule: TenantOverviewRuleReason;
  level: NotificationUrgency | undefined;
  /** Only the viewer's own rules met it; a team's rule is the default and carries no mark. */
  yours: boolean;
}

/** The live facts a fixed reason already states, so a rule on one of them adds nothing beside it. */
const STATED_BY: Partial<Record<TenantOverviewAttentionKind, readonly { dataset: string; field: string }[]>> = {
  [TenantOverviewAttentionKind.NoRecentReading]: [{ dataset: "current_status", field: "hoursSinceReading" }],
};

const LEVEL_ORDER: readonly NotificationUrgency[] = [
  NotificationUrgency.Info,
  NotificationUrgency.Warn,
  NotificationUrgency.Hazard,
  NotificationUrgency.Urgent,
];

function rank(level: NotificationUrgency | undefined): number {
  return level ? LEVEL_ORDER.indexOf(level) : -1;
}

/** The rule reasons to show, without those whose fact one of the fixed reasons states already. */
export function flagReasons(attention: readonly TenantOverviewAttention[] | undefined): FlagReason[] {
  const all = attention ?? [];
  const stated = all.flatMap((reason) => (reason.kind ? (STATED_BY[reason.kind] ?? []) : []));
  return all
    .filter((reason) => reason.kind === TenantOverviewAttentionKind.FlagRule && reason.rule)
    .map((reason) => ({ rule: reason.rule!, level: reason.level }))
    .filter(({ rule }) => !stated.some((fact) => fact.dataset === rule.dataset && fact.field === rule.field));
}

/**
 * The facts of `reasons`, each once: the same rule held by two teams states one figure, as the API already shows a
 * personal rule a team holds the same only as the team's. Rules that differ in comparison or value stay apart, so a
 * personal rule keeps its mark. A fact keeps the highest level of its rules, and is the viewer's own only when no
 * team's rule met it.
 */
export function flagFacts(reasons: readonly FlagReason[]): FlagFact[] {
  const facts = new Map<string, FlagFact>();
  for (const { rule, level } of reasons) {
    const key = `${rule.dataset}.${rule.field}.${rule.days ?? "now"}.${rule.comparison}.${rule.ruleValue}`;
    const yours = rule.source !== FlagRuleSource.Team;
    const held = facts.get(key);
    if (!held) {
      facts.set(key, { key, rule, level, yours });
      continue;
    }
    held.yours = held.yours && yours;
    if (rank(level) > rank(held.level)) held.level = level;
  }
  return [...facts.values()];
}

/** A level whose word shows beside its fact, so it never reads the same as a warning. */
export function isMarkedLevel(level: NotificationUrgency | undefined): boolean {
  return rank(level) >= rank(NotificationUrgency.Hazard);
}

/** A rule level its fact is stated with more weight at. */
export function isStrongLevel(level: NotificationUrgency | undefined): boolean {
  return rank(level) >= rank(NotificationUrgency.Warn);
}
