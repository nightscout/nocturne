import {
  FlagFactBandKind,
  FlagFactGlucose,
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
  type CustomReportFlagFact,
  type CustomReportFlagFactBand,
  type FlagRule,
  type FlagRulePreview,
  type TenantOverviewRuleReason,
} from "@nocturne/api-client";
import {
  bgLabel,
  bgRange,
  formatLocale,
  bgText,
  roundedPercent,
  wholePercent,
} from "#lib/utils/formatting.js";
import { ratePerMinuteText } from "#lib/components/alerts/summarizeCondition.svelte.js";
import { daysText } from "#lib/utils/count-phrases.svelte.js";
import { plural } from "#lib/utils/plural.js";
import { isMarkedLevel } from "./flag-reasons.js";
import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";

/** What the API says a fact's value is: its unit, and whether and how it measures glucose. */
export type FactMeasure = Pick<TenantOverviewRuleReason, "unit" | "glucose">;

export function measureOf(
  fact: Pick<CustomReportFlagFact, "field" | "glucose"> | undefined
): FactMeasure | undefined {
  return fact && { unit: fact.field.unit, glucose: fact.glucose };
}

/**
 * The unit a viewer enters and reads a fact in: the viewer's glucose unit, per minute for a rate,
 * else the fact's own.
 */
export function factUnitLabel(measure: FactMeasure | undefined): string | null {
  if (measure?.glucose === FlagFactGlucose.Level) return bgLabel();
  if (measure?.glucose === FlagFactGlucose.RatePerMinute) return `${bgLabel()}/min`;
  return measure?.unit || null;
}

/**
 * A fact's value as the viewer reads it: glucose, and glucose per minute, in the viewer's unit,
 * anything else in the fact's own unit.
 */
export function factValue(value: number, measure: FactMeasure | undefined): string {
  if (measure?.glucose === FlagFactGlucose.Level) return `${bgText(value)} ${bgLabel()}`;
  if (measure?.glucose === FlagFactGlucose.RatePerMinute) return ratePerMinuteText(value);
  const unit = measure?.unit;
  if (unit === "%") return roundedPercent(value, 1);
  const figure = value.toLocaleString(formatLocale(), { maximumFractionDigits: 1 });
  if (!unit) return figure;
  return `${figure} ${unit}`;
}

/**
 * What a person's figure is and the rule it met, as one sentence: the full statement behind a row's
 * short phrase. A team's rule is the default, so only the viewer's own says whose it is. A fact,
 * never advice.
 */
export function ruleReasonPhrase(rule: TenantOverviewRuleReason): string {
  const label = rule.label ?? "";
  const value = factValue(rule.value ?? 0, rule);
  const threshold = factValue(rule.ruleValue ?? 0, rule);
  const below = rule.comparison === FlagRuleComparison.Below;
  const yours = rule.source !== FlagRuleSource.Team;
  if (rule.days == null) {
    if (yours)
      return below
        ? `${label}: ${value}. Your rule: below ${threshold}`
        : `${label}: ${value}. Your rule: above ${threshold}`;
    return below
      ? `${label}: ${value}. Rule: below ${threshold}`
      : `${label}: ${value}. Rule: above ${threshold}`;
  }
  const period = daysText(rule.days);
  if (yours)
    return below
      ? `${label}: ${value} in the last ${period}. Your rule: below ${threshold}`
      : `${label}: ${value} in the last ${period}. Your rule: above ${threshold}`;
  return below
    ? `${label}: ${value} in the last ${period}. Rule: below ${threshold}`
    : `${label}: ${value} in the last ${period}. Rule: above ${threshold}`;
}

/**
 * A glucose band's short name: its edge in the viewer's unit, else the person's own range for a
 * band of it, else the consensus range of the person's target group, whose edges differ per person.
 * Null for a band of a kind this build does not know.
 */
function bandShortLabel(
  band: CustomReportFlagFactBand,
  range: string | null | undefined
): string | null {
  const own = range === "own";
  switch (band.kind) {
    case FlagFactBandKind.InRange:
      return band.fromMgdl != null && band.toMgdl != null ? "TIR" : own ? "In own range" : "TIR";
    case FlagFactBandKind.VeryLow:
    case FlagFactBandKind.Below:
      return band.toMgdl != null
        ? belowLabel(band.toMgdl)
        : own
          ? "Below own range"
          : "Below range";
    case FlagFactBandKind.Above:
    case FlagFactBandKind.VeryHigh:
      return band.fromMgdl != null
        ? aboveLabel(band.fromMgdl)
        : own
          ? "Above own range"
          : "Above range";
    default:
      return null;
  }
}

/**
 * A fact's short name, for a row's summary and a rule's chip: a glucose band by its edge, any other
 * fact by `label`.
 */
export function factShortLabel(
  fact: Pick<CustomReportFlagFact, "band" | "range"> | undefined,
  label: string
): string {
  return (fact?.band && bandShortLabel(fact.band, fact.range)) || label;
}

/**
 * A rule's reason as a short phrase: the fact's short name, the person's figure and, for a period
 * fact, the period, so one fact over two periods never reads as two figures for one: `TIR 43% (14
 * days)`. `fact` is the rule's fact from the catalogue; without it the fact is named by its full
 * label. A band is named by the edges the reason carries, which for a consensus band are those of
 * the person's own target group.
 */
export function ruleReasonShort(
  rule: TenantOverviewRuleReason,
  fact: Pick<CustomReportFlagFact, "band" | "range"> | undefined
): string {
  const band =
    fact?.band && rule.band
      ? { ...fact.band, fromMgdl: rule.band.fromMgdl, toMgdl: rule.band.toMgdl }
      : fact?.band;
  const name = factShortLabel(fact && { ...fact, band }, rule.label ?? "");
  const figure = `${name} ${factValue(rule.value ?? 0, rule)}`;
  return rule.days == null ? figure : `${figure} (${daysText(rule.days)})`;
}

/**
 * A rule's reason as one line of a row's flag list: {@link ruleReasonShort}, then the rule it met,
 * `TIR 43.6% (14 days). Rule: below 50%`. A team's rule is the default, so only the viewer's own
 * says whose it is.
 */
export function ruleReasonLine(
  rule: TenantOverviewRuleReason,
  fact: Pick<CustomReportFlagFact, "band" | "range"> | undefined
): string {
  const short = ruleReasonShort(rule, fact);
  const threshold = factValue(rule.ruleValue ?? 0, rule);
  const below = rule.comparison === FlagRuleComparison.Below;
  if (rule.source !== FlagRuleSource.Team)
    return below
      ? `${short}. Your rule: below ${threshold}`
      : `${short}. Your rule: above ${threshold}`;
  return below ? `${short}. Rule: below ${threshold}` : `${short}. Rule: above ${threshold}`;
}

/**
 * A rule as a chip: the fact's short name, the comparison as a sign, and the period, `TIR < 50% ·
 * 14 days`.
 */
export function ruleChipText(
  rule: Pick<FlagRule, "days" | "comparison" | "value">,
  fact: Pick<CustomReportFlagFact, "band" | "field" | "glucose" | "range"> | undefined,
  label: string
): string {
  const name = factShortLabel(fact, label);
  const value = factValue(rule.value ?? 0, measureOf(fact));
  const below = rule.comparison === FlagRuleComparison.Below;
  if (rule.days == null) return below ? `${name} < ${value}` : `${name} > ${value}`;
  const period = daysText(rule.days);
  return below ? `${name} < ${value} · ${period}` : `${name} > ${value} · ${period}`;
}

/**
 * The detail a rule's reason states beside its phrase: the own range it was measured against, and
 * low coverage.
 */
export function ruleReasonDetails(rule: TenantOverviewRuleReason): string[] {
  const details: string[] = [];
  const bound = rule.bound;
  if (bound?.low != null && bound.high != null) {
    const range = bgRange(bound.low, bound.high);
    details.push(
      bound.variesOverDay ? `Own range ${range}, varies by time of day` : `Own range ${range}`
    );
  }
  if (rule.coverage != null) {
    // Coverage is stated only below the sufficiency mark, so it must never round up to read as the mark.
    const worn = wholePercent(Math.floor(rule.coverage));
    details.push(`Limited data: sensor worn ${worn} of the time`);
  }
  return details;
}

/**
 * Everything a rule's reason states, one line each: its sentence, its details, the team that holds
 * the rule, and the level its owner gave it where the row marks that level ({@link isMarkedLevel}),
 * so a flag at the default level is not read out as a warning.
 */
export function ruleReasonLines(
  rule: TenantOverviewRuleReason,
  level?: NotificationUrgency | null
): string[] {
  const lines = [ruleReasonPhrase(rule), ...ruleReasonDetails(rule)];
  if (rule.team?.name) lines.push(`Team: ${rule.team.name}`);
  if (isMarkedLevel(level ?? undefined)) lines.push(`Level: ${ruleLevelLabel(level)}`);
  return lines;
}

/** A rule, or a data filter, as a sentence. `label` is the fact's label. */
export function ruleSentence(
  rule: Pick<FlagRule, "days" | "comparison" | "value">,
  label: string,
  measure: FactMeasure | undefined
): string {
  const value = factValue(rule.value ?? 0, measure);
  const below = rule.comparison === FlagRuleComparison.Below;
  if (rule.days == null) {
    return below ? `${label} is below ${value}` : `${label} is above ${value}`;
  }
  const period = daysText(rule.days);
  return below
    ? `${label} in the last ${period} is below ${value}`
    : `${label} in the last ${period} is above ${value}`;
}

/** A rule's level as a word. A rule with no level is a warning, the level a new rule takes. */
export function ruleLevelLabel(level: NotificationUrgency | null | undefined): string {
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

/**
 * How many people a draft rule flags now, of how many it was checked for. Null until one person is
 * checked.
 */
export function previewSentence(preview: FlagRulePreview): string | null {
  if (preview.checked === 0) return null;
  return `This rule flags ${preview.flagged} of ${plural(preview.checked, ["# person", "# people"])}.`;
}

/** The people whose figure is not read yet, which a later count includes. */
export function previewPendingSentence(pending: number): string {
  return `The data of ${plural(pending, ["# more person", "# more people"])} is loading.`;
}

/**
 * The count of a draft after its re-reads ran out with the figures of `pending` people still not
 * read.
 */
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
