import {
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
  type FlagRule,
  type FlagRulePreview,
  type TenantOverviewRuleReason,
} from "@nocturne/api-client";
import { bg, bgLabel, bgRange, formatLocale } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";

/** The unit the API gives every glucose fact and rule value in. */
export const GLUCOSE_FACT_UNIT = "mg/dL";

/** A fact's value as the viewer reads it: glucose in the viewer's unit, anything else in the fact's own unit. */
export function factValue(value: number, unit: string | null | undefined): string {
  if (unit === GLUCOSE_FACT_UNIT) return `${bg(value)} ${bgLabel()}`;
  const figure = value.toLocaleString(formatLocale(), { maximumFractionDigits: 1 });
  if (!unit) return figure;
  return unit === "%" ? `${figure}%` : `${figure} ${unit}`;
}

function periodText(days: number): string {
  return plural(days, ["# day", "# days"]);
}

/**
 * What a person's figure is and the rule it met, as one sentence: the full statement behind a row's short phrase.
 * A team's rule is the default, so only the viewer's own says whose it is. A fact, never advice.
 */
export function ruleReasonPhrase(rule: TenantOverviewRuleReason): string {
  const label = rule.label ?? "";
  const value = factValue(rule.value ?? 0, rule.unit);
  const threshold = factValue(rule.ruleValue ?? 0, rule.unit);
  const below = rule.comparison === FlagRuleComparison.Below;
  const yours = rule.source !== FlagRuleSource.Team;
  if (rule.days == null) {
    if (yours)
      return below
        ? `${label}: ${value}. Your rule: below ${threshold}`
        : `${label}: ${value}. Your rule: above ${threshold}`;
    return below ? `${label}: ${value}. Rule: below ${threshold}` : `${label}: ${value}. Rule: above ${threshold}`;
  }
  const period = periodText(rule.days);
  if (yours)
    return below
      ? `${label}: ${value} in the last ${period}. Your rule: below ${threshold}`
      : `${label}: ${value} in the last ${period}. Your rule: above ${threshold}`;
  return below
    ? `${label}: ${value} in the last ${period}. Rule: below ${threshold}`
    : `${label}: ${value} in the last ${period}. Rule: above ${threshold}`;
}

/** The consensus range edges the glucose time facts are named by, in mg/dL. */
const CONSENSUS_VERY_LOW = 54;
const CONSENSUS_LOW = 70;
const CONSENSUS_HIGH = 180;
const CONSENSUS_VERY_HIGH = 250;

/** A fact's short name, for a row's summary and a rule's chip; null where the fact's own label is short enough. */
function shortLabelOf(dataset: string | null | undefined, field: string | null | undefined): string | null {
  switch (`${dataset}.${field}`) {
    case "glucose_statistics.timeInRangePercent":
      return "TIR";
    case "glucose_statistics.timeBelow":
      return `Below ${bg(CONSENSUS_LOW)}`;
    case "glucose_statistics.timeVeryLow":
      return `Below ${bg(CONSENSUS_VERY_LOW)}`;
    case "glucose_statistics.timeAbove":
      return `Above ${bg(CONSENSUS_HIGH)}`;
    case "glucose_statistics.timeVeryHigh":
      return `Above ${bg(CONSENSUS_VERY_HIGH)}`;
    case "glucose_statistics.timeInOwnRange":
      return "In own range";
    case "glucose_statistics.timeBelowOwnRange":
      return "Below own range";
    case "glucose_statistics.timeAboveOwnRange":
      return "Above own range";
    case "glucose_statistics.mean":
      return "Mean";
    case "glucose_statistics.sensorWornPercent":
      return "Wear";
    case "current_status.hoursSinceReading":
      return "Since last reading";
    case "current_status.sensorHoursLeft":
      return "Sensor time left";
    case "current_status.siteHoursLeft":
      return "Site time left";
    case "current_status.insulinOnBoard":
      return "IOB";
    case "current_status.carbsOnBoard":
      return "COB";
    default:
      return null;
  }
}

/** A fact's short name: `label`, the fact's full label, where it has none. */
export function factShortLabel(
  dataset: string | null | undefined,
  field: string | null | undefined,
  label: string
): string {
  return shortLabelOf(dataset, field) ?? label;
}

/**
 * A rule's reason as a short phrase: the fact's short name, the person's figure and, for a period fact, the period,
 * so one fact over two periods never reads as two figures for one: `TIR 43% (14 days)`.
 */
export function ruleReasonShort(rule: TenantOverviewRuleReason): string {
  const figure = `${factShortLabel(rule.dataset, rule.field, rule.label ?? "")} ${factValue(rule.value ?? 0, rule.unit)}`;
  return rule.days == null ? figure : `${figure} (${periodText(rule.days)})`;
}

/** A rule as a chip: the fact's short name, the comparison as a sign, and the period, `TIR < 50% · 14 days`. */
export function ruleChipText(
  rule: Pick<FlagRule, "dataset" | "field" | "days" | "comparison" | "value">,
  label: string,
  unit: string | null | undefined
): string {
  const name = factShortLabel(rule.dataset, rule.field, label);
  const value = factValue(rule.value ?? 0, unit);
  const below = rule.comparison === FlagRuleComparison.Below;
  if (rule.days == null) return below ? `${name} < ${value}` : `${name} > ${value}`;
  const period = periodText(rule.days);
  return below ? `${name} < ${value} · ${period}` : `${name} > ${value} · ${period}`;
}

/** The detail a rule's reason states beside its phrase: the own range it was measured against, and low coverage. */
export function ruleReasonDetails(rule: TenantOverviewRuleReason): string[] {
  const details: string[] = [];
  const bound = rule.bound;
  if (bound?.low != null && bound.high != null) {
    const range = bgRange(bound.low, bound.high);
    details.push(bound.variesOverDay ? `Own range ${range}, varies by time of day` : `Own range ${range}`);
  }
  if (rule.coverage != null) {
    // Coverage is stated only below the sufficiency mark, so it must never round up to read as the mark.
    const worn = Math.floor(rule.coverage).toLocaleString(formatLocale());
    details.push(`Limited data: sensor worn ${worn}% of the time`);
  }
  return details;
}

/** The word for a rule's level; null for a rule with none. */
export function ruleLevelWord(level: NotificationUrgency | null | undefined): string | null {
  switch (level) {
    case NotificationUrgency.Info:
      return "Info";
    case NotificationUrgency.Warn:
      return "Warning";
    case NotificationUrgency.Hazard:
      return "Hazard";
    case NotificationUrgency.Urgent:
      return "Urgent";
    default:
      return null;
  }
}

/**
 * Everything a rule's reason states, one line each: its sentence, its details, the team that holds the rule, and
 * the level its owner gave it.
 */
export function ruleReasonLines(
  rule: TenantOverviewRuleReason,
  level?: NotificationUrgency | null
): string[] {
  const lines = [ruleReasonPhrase(rule), ...ruleReasonDetails(rule)];
  if (rule.team?.name) lines.push(`Team: ${rule.team.name}`);
  const word = ruleLevelWord(level);
  if (word) lines.push(`Level: ${word}`);
  return lines;
}

/** A rule, or a data filter, as a sentence. `label` is the fact's label. */
export function ruleSentence(
  rule: Pick<FlagRule, "days" | "comparison" | "value">,
  label: string,
  unit: string | null | undefined
): string {
  const value = factValue(rule.value ?? 0, unit);
  const below = rule.comparison === FlagRuleComparison.Below;
  if (rule.days == null) {
    return below ? `${label} is below ${value}` : `${label} is above ${value}`;
  }
  const period = periodText(rule.days);
  return below
    ? `${label} in the last ${period} is below ${value}`
    : `${label} in the last ${period} is above ${value}`;
}

/** A rule's level as a word. */
export function ruleLevelLabel(level: NotificationUrgency | undefined): string {
  switch (level) {
    case NotificationUrgency.Info:
      return "Information";
    case NotificationUrgency.Hazard:
      return "Hazard";
    case NotificationUrgency.Urgent:
      return "Urgent";
    default:
      return "Warning";
  }
}

/** How many people a draft rule flags now, of how many it was checked for. Null until one person is checked. */
export function previewSentence(preview: FlagRulePreview): string | null {
  if (preview.checked === 0) return null;
  return `This rule flags ${preview.flagged} of ${plural(preview.checked, ["# person", "# people"])}.`;
}

/** The people whose figure is not read yet, which a later count includes. */
export function previewPendingSentence(pending: number): string {
  return `The data of ${plural(pending, ["# more person", "# more people"])} is loading.`;
}

/** The count of a draft after its re-reads ran out with the figures of `pending` people still not read. */
export function previewIncompleteSentence(pending: number): string {
  return `The count is not complete. The data of ${plural(pending, ["# more person", "# more people"])} did not load.`;
}

/** A draft whose rule has nobody to apply to. `team`: a team's rule. */
export function previewNoPeopleSentence(team: boolean): string {
  return team ? "This team follows no people that you can see." : "You follow no people.";
}

/** How many of the people a rule applies to it cannot be checked for. `team`: a team's rule. */
export function cannotCheckSentence(count: number, team: boolean): string {
  return team
    ? `Cannot be checked for ${count} of the people this team follows that you can see.`
    : `Cannot be checked for ${count} of the people you follow.`;
}
