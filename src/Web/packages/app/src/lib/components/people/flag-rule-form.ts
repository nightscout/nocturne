import {
  FlagFactGlucose,
  FlagRuleComparison,
  NotificationUrgency,
  type CustomReportFlagFact,
  type FlagRule,
  type FlagRulePreset,
  type FlagRuleRequest,
} from "@nocturne/api-client";
import {
  convertFromDisplayUnits,
  convertRateFromDisplayUnits,
  convertRateToDisplayUnits,
  convertToDisplayUnits,
} from "@nocturne/ui/glucose";
import { opening, sentBack, type Opened } from "#lib/utils/opened-value.js";
import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";

/** The levels a rule may give, most quiet first. */
export const RULE_LEVELS = [
  NotificationUrgency.Info,
  NotificationUrgency.Warn,
  NotificationUrgency.Hazard,
] as const;

export const DEFAULT_RULE_LEVEL = NotificationUrgency.Warn;

/** Whose rules the editor shows: the viewer's own, or a team's. */
export type FlagRuleOwner = { kind: "personal" } | { kind: "team"; teamId: string };

/** A rule as the editor holds it: its value in the unit the viewer reads the fact in. */
export interface RuleDraft {
  dataset: string;
  field: string;
  /** The last N days of a period fact; null for a fact as it is now. */
  days: number | null;
  comparison: FlagRuleComparison;
  value: number;
  level: NotificationUrgency;
  /** See {@link Opened}: a rule the viewer does not change is sent as it was. */
  opened?: Opened;
}

export function factKey(dataset: string | undefined, field: string | undefined): string {
  return `${dataset ?? ""}.${field ?? ""}`;
}

export function findFact(
  facts: CustomReportFlagFact[],
  dataset: string | undefined,
  field: string | undefined
): CustomReportFlagFact | undefined {
  return facts.find((fact) => fact.dataset === dataset && fact.field.name === field);
}

export function isPeriodFact(fact: CustomReportFlagFact): boolean {
  return fact.maxDays != null;
}

/**
 * A value in the fact's unit as the viewer enters it: glucose, and a glucose rate, in the viewer's
 * unit.
 */
export function toDisplayValue(
  value: number,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): number {
  switch (fact.glucose) {
    case FlagFactGlucose.Level:
      return convertToDisplayUnits(value, units);
    case FlagFactGlucose.RatePerMinute:
      return convertRateToDisplayUnits(value, units);
    default:
      return value;
  }
}

/** A value the viewer entered, in the fact's unit: glucose in mg/dL, a rate in mg/dL per minute. */
export function fromDisplayValue(
  value: number,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): number {
  switch (fact.glucose) {
    case FlagFactGlucose.Level:
      return convertFromDisplayUnits(value, units);
    case FlagFactGlucose.RatePerMinute:
      return convertRateFromDisplayUnits(value, units);
    default:
      return value;
  }
}

export function draftOfPreset(
  preset: FlagRulePreset,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): RuleDraft {
  return {
    dataset: preset.dataset,
    field: preset.field,
    days: preset.days ?? null,
    comparison: preset.comparison,
    ...opening(preset.value, toDisplayValue(preset.value, fact, units)),
    level: DEFAULT_RULE_LEVEL,
  };
}

/** A new draft for a fact chosen from the full list: a period fact starts on 14 days. */
export function draftOfFact(fact: CustomReportFlagFact): RuleDraft {
  return {
    dataset: fact.dataset,
    field: fact.field.name,
    days: isPeriodFact(fact) ? 14 : null,
    comparison: FlagRuleComparison.Above,
    value: 0,
    level: DEFAULT_RULE_LEVEL,
  };
}

export function draftOfRule(
  rule: FlagRule,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): RuleDraft {
  return {
    dataset: rule.dataset ?? fact.dataset,
    field: rule.field ?? fact.field.name,
    days: rule.days ?? null,
    comparison: rule.comparison ?? FlagRuleComparison.Above,
    ...opening(rule.value ?? 0, toDisplayValue(rule.value ?? 0, fact, units)),
    level: rule.level ?? DEFAULT_RULE_LEVEL,
  };
}

/**
 * The body the API takes for a draft: the value in the fact's unit, and no range for a fact as it
 * is now.
 */
export function requestOf(
  draft: RuleDraft,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): FlagRuleRequest {
  return {
    dataset: draft.dataset,
    field: draft.field,
    days: isPeriodFact(fact) ? (draft.days ?? undefined) : undefined,
    comparison: draft.comparison,
    value: sentBack(draft.value, draft.opened, (value) => fromDisplayValue(value, fact, units)),
    level: draft.level,
  };
}
