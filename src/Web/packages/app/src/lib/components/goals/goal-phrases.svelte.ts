import {
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalUncheckableReason,
  type GoalRecordEntry,
  type GoalView,
} from "@nocturne/api-client";
import { scopeLabels } from "#lib/constants/scope-labels.svelte.js";
import { bg, bgDelta, bgLabel, bgRange, formatLocale, formatMediumDate, formatNumber } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import { displayChange, onePlacePercent, wholePercent } from "#lib/components/people/review-format.js";
import { changeSentence } from "#lib/components/people/review-phrases.svelte.js";

/** The unit the API gives a glucose fact's values in; the page shows them in the reader's unit. */
const GLUCOSE_UNIT = "mg/dL";

const isGlucose = (goal: Pick<GoalView, "unit">) => goal.unit === GLUCOSE_UNIT;

/** A percent under 10 keeps one place, so 2.8% does not read as 3%. */
const percentPlaces = (value: number) => (value < 10 && !Number.isInteger(value) ? 1 : 0);

/** A value of the goal's fact with its unit, in the reader's glucose unit. */
export function measureValue(goal: Pick<GoalView, "unit">, value: number): string {
  if (goal.unit === "%") return percentPlaces(value) ? onePlacePercent(value) : wholePercent(value);
  if (isGlucose(goal)) return `${bg(value)} ${bgLabel()}`;
  return goal.unit ? `${formatNumber(value)} ${goal.unit}` : formatNumber(value);
}

/** The value and its unit apart, for a figure set large beside a small unit. */
export function figureParts(goal: Pick<GoalView, "unit">, value: number): { value: string; unit: string } {
  if (isGlucose(goal)) return { value: String(bg(value)), unit: bgLabel() };
  const digits = goal.unit === "%" ? percentPlaces(value) : 0;
  return {
    value: value.toLocaleString(formatLocale(), { minimumFractionDigits: digits, maximumFractionDigits: digits }),
    unit: goal.unit ?? "",
  };
}

/** The goal as a rule: "At least 60% by 1 Mar 2027". */
export function goalRule(goal: Pick<GoalView, "unit" | "comparison" | "value" | "dueOn">): string {
  const value = measureValue(goal, goal.value);
  const rule = goal.comparison === GoalComparison.AtLeast ? `At least ${value}` : `At most ${value}`;
  return goal.dueOn ? `${rule} by ${formatMediumDate(goal.dueOn)}` : rule;
}

/** The rule inside a sentence: "at least 60% by 1 Mar 2027". */
function ruleInSentence(goal: Pick<GoalView, "unit" | "comparison" | "value" | "dueOn">): string {
  const value = measureValue(goal, goal.value);
  const rule = goal.comparison === GoalComparison.AtLeast ? `at least ${value}` : `at most ${value}`;
  return goal.dueOn ? `${rule} by ${formatMediumDate(goal.dueOn)}` : rule;
}

/** The glucose the fact counts, in the reader's unit: "70-180 mg/dL", "under 70 mg/dL" or "over 180 mg/dL". */
function countedRange(goal: Pick<GoalView, "range">): string | null {
  const low = goal.range?.low;
  const high = goal.range?.high;
  if (low != null && high != null) return bgRange(low, high);
  if (high != null) return `under ${bg(high)} ${bgLabel()}`;
  if (low != null) return `over ${bg(low)} ${bgLabel()}`;
  return null;
}

/**
 * The fact's name with the glucose it counts: "Time in consensus range, 70-180 mg/dL". An own range that changes
 * during the day is given by its widest limits, and the name says so.
 */
export function measureName(goal: Pick<GoalView, "label" | "range">): string {
  const range = countedRange(goal);
  if (!range) return goal.label;
  return goal.range?.variesOverDay ? `${goal.label}, ${range} at the widest limits` : `${goal.label}, ${range}`;
}

/** A distance or a change in the fact's unit: points for a percent. */
function amount(goal: Pick<GoalView, "unit">, size: number): string {
  if (goal.unit === "%") return plural(Math.round(size), ["# point", "# points"]);
  if (isGlucose(goal)) return `${bgDelta(size, false)} ${bgLabel()}`;
  return goal.unit ? `${formatNumber(size)} ${goal.unit}` : formatNumber(size);
}

/** Where the figure stands against the goal, as the API judged it. Empty when there is nothing to state. */
export function standing(goal: GoalView): string {
  const progress = goal.progress;
  if (!progress) return "";
  const days = formatNumber(goal.days);
  switch (progress.outcome) {
    case GoalOutcome.Met:
      return "Met.";
    case GoalOutcome.NoData:
      return `No data in the last ${days} days.`;
    case GoalOutcome.TooLittleData:
      return progress.coverage == null
        ? `Too little data in the last ${days} days.`
        : `Too little data. The sensor data covers ${wholePercent(progress.coverage)} of the last ${days} days.`;
    default: {
      if (progress.distance == null) return "Not met.";
      const size = amount(goal, Math.abs(progress.distance));
      return progress.distance < 0 ? `${size} below the goal.` : `${size} above the goal.`;
    }
  }
}

/** The change from the previous period, or why there is none to state. Empty when the goal has no figure. */
export function changeLine(goal: GoalView): string {
  const progress = goal.progress;
  if (!progress || progress.value == null) return "";
  const days = formatNumber(goal.days);
  if (progress.previousOutcome === GoalOutcome.TooLittleData || progress.previousOutcome === GoalOutcome.NoData)
    return `The previous ${days} days had too little data to compare.`;
  const change = displayChange(progress.change);
  if (!change) return "";
  if (goal.unit === "%") return changeSentence(change, goal.days);
  if (change.direction === "none") return `No change from the previous ${days} days.`;
  const size = amount(goal, Math.abs(progress.change ?? 0));
  return change.direction === "up"
    ? `Up ${size} from the previous ${days} days.`
    : `Down ${size} from the previous ${days} days.`;
}

/** The quiet statement of when the goal was first reached, if it was. */
export function reachedLine(goal: Pick<GoalView, "reachedAt">): string | null {
  return goal.reachedAt ? `Reached ${formatMediumDate(goal.reachedAt)}.` : null;
}

/** Why the reader gets no progress for the goal, or null when they do. */
export function uncheckableLine(goal: Pick<GoalView, "uncheckable" | "missingScope">): string | null {
  switch (goal.uncheckable) {
    case GoalUncheckableReason.HistoryLimited:
      return "24 hours only. Progress over a period is not available.";
    case GoalUncheckableReason.MissingScope: {
      const labels: Record<string, string> = scopeLabels();
      const scope = goal.missingScope ? labels[goal.missingScope] : undefined;
      return scope
        ? `Your access does not include "${scope}". Progress is not available.`
        : "Your access does not include this data. Progress is not available.";
    }
    case GoalUncheckableReason.UnknownFact:
      return "Nocturne cannot measure this goal. Progress is not available.";
    default:
      return null;
  }
}

/** Whether the page states a met or not met judgement for the goal: only for a goal in force with a judged figure. */
export function isJudged(goal: GoalView): boolean {
  const outcome = goal.progress?.outcome;
  return goal.state === GoalState.Active && (outcome === GoalOutcome.Met || outcome === GoalOutcome.NotMet);
}

/** The terms of a goal that a line of its record states. */
type RecordedGoal = Pick<GoalView, "unit" | "comparison" | "value" | "dueOn">;

/**
 * One line of a goal's record, with the goal's rule, since a record can hold the steps before the goal too.
 * `viewerId` is the reader's own subject, who is written as "You".
 */
export function recordLine(goal: RecordedGoal, entry: GoalRecordEntry, viewerId: string | undefined): string {
  if (entry.kind === GoalEventKind.Reached) return `Reached ${ruleInSentence({ ...goal, dueOn: undefined })}.`;
  const rule = ruleInSentence(goal);
  const isViewer = !!entry.subjectId && entry.subjectId === viewerId;
  const who = isViewer ? "You" : (entry.name ?? "A person whose account was deleted");
  switch (entry.kind) {
    case GoalEventKind.Set:
      return `${who} set ${rule}.`;
    case GoalEventKind.Proposed:
      return `${who} proposed ${rule}.`;
    case GoalEventKind.Agreed:
      return `${who} agreed to ${rule}.`;
    case GoalEventKind.Declined:
      return `${who} declined ${rule}.`;
    case GoalEventKind.Retired:
      return `${who} retired ${rule}.`;
    default:
      return `${who} replaced ${rule} with a next step.`;
  }
}

/** How a goal that is no longer in force ended. */
export function endedLine(goal: Pick<GoalView, "state" | "endedAt">): string {
  const on = goal.endedAt ? ` ${formatMediumDate(goal.endedAt)}` : "";
  switch (goal.state) {
    case GoalState.Reached:
      return `Reached and replaced${on}.`;
    case GoalState.Retired:
      return `Retired${on}.`;
    case GoalState.Declined:
      return `Declined${on}.`;
    default:
      return `Replaced${on}.`;
  }
}

/** What a screen reader says for the bar and its pin. */
export function pinLabel(goal: GoalView): string {
  const rule = ruleInSentence(goal);
  if (goal.state === GoalState.Proposed) return `Goal: ${rule}. Proposed. Not in force.`;
  const value = goal.progress?.value;
  if (value == null) return `Goal: ${rule}.`;
  const figure = measureValue(goal, value);
  if (!isJudged(goal)) return `${figure}. Goal: ${rule}.`;
  return `${figure}. Goal: ${rule}. ${goal.progress?.met ? "Met" : "Not met"}.`;
}
