import { GoalComparison, GoalState, type GoalView } from "@nocturne/api-client";
import type { PinnedGoal } from "#lib/components/goals/goal-phrases.svelte.js";
import { GLUCOSE_FACT_UNIT } from "#lib/components/people/flag-rule-text.svelte.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { bg, bgLabel, formatLocale, formatMediumDateRange } from "#lib/utils/formatting.js";
import { startOfLocalDay } from "#lib/utils/now.js";
import { plural } from "#lib/utils/plural.js";

/** A figure's fact in the reports engine, by the dataset and field a goal names. */
export type GoalFact = Pick<GoalView, "dataset" | "field">;

/** The range a report shows: its first and last day, and how many days it covers. */
export interface ReportRange {
  readonly from: Date;
  readonly to: Date;
  readonly dayCount: number;
}

const GLUCOSE_STATISTICS = "glucose_statistics";

/**
 * The facts behind the figure strips' glucose figures. Each is the figure range analytics gives the
 * strip, which the API's strip fact tests pin. The estimated A1c has none: its nearest fact, GMI,
 * is another formula.
 */
export const STRIP_FACTS = {
  timeInRange: { dataset: GLUCOSE_STATISTICS, field: "timeInRangePercent" },
  timeBelow: { dataset: GLUCOSE_STATISTICS, field: "timeBelow" },
  timeAbove: { dataset: GLUCOSE_STATISTICS, field: "timeAbove" },
  cv: { dataset: GLUCOSE_STATISTICS, field: "cv" },
  mean: { dataset: GLUCOSE_STATISTICS, field: "mean" },
} as const satisfies Record<string, GoalFact>;

/**
 * The goal in force on `fact` that the reader can check. A goal the API marks uncheckable (a
 * missing scope, or a reader limited to 24 hours) is one whose figure the reader cannot see, so it
 * gives no note.
 */
export function activeGoalFor(goals: readonly GoalView[], fact: GoalFact): GoalView | undefined {
  return goals.find(
    (goal) =>
      goal.state === GoalState.Active &&
      goal.uncheckable == null &&
      goal.dataset === fact.dataset &&
      goal.field === fact.field
  );
}

/**
 * The pin under a figure: the goal in force on its fact with the report's figure as the fill, or
 * none where no goal is in force, the reader cannot check it, or the report has no figure to fill
 * it with. It carries no outcome, so the pin states no judgement: that is the API's, over the
 * goal's own window, never the report's range.
 */
export function figurePin(
  goals: readonly GoalView[] | undefined,
  fact: GoalFact,
  figure: number | undefined
): PinnedGoal | undefined {
  if (figure == null || !goals) return undefined;
  const goal = activeGoalFor(goals, fact);
  return goal ? { ...goal, progress: { value: figure } } : undefined;
}

/**
 * A goal's value as it is stored, never rounded: a rounded value could read as met where the API
 * judges it not met. A glucose value converted to mmol/L takes the figure's own precision, so the
 * two compare as the figure is shown.
 */
function goalValue(value: number, unit: string | null | undefined): string {
  const stored = (n: number) => n.toLocaleString(formatLocale(), { maximumFractionDigits: 20 });
  if (unit === GLUCOSE_FACT_UNIT)
    return glucoseUnits.current === "mmol"
      ? `${bg(value)} ${bgLabel()}`
      : `${stored(value)} ${bgLabel()}`;
  if (!unit) return stored(value);
  return unit === "%" ? `${stored(value)}%` : `${stored(value)} ${unit}`;
}

/**
 * Whether `report` shows the goal's own window: the goal's days, ending today. A report over the
 * same number of days that ends earlier shows another window.
 */
function showsGoalWindow(goal: GoalView, report: ReportRange, now: number): boolean {
  return (
    report.dayCount === goal.days && startOfLocalDay(report.to.getTime()) === startOfLocalDay(now)
  );
}

/**
 * A goal as the note under its figure: its terms and its window, and the report's dates where it
 * shows another window. It states the goal only; whether the goal is met is the API's judgement
 * over the goal's own window, never the report's range.
 */
export function goalNote(goal: GoalView, report: ReportRange, now: number): string {
  const value = goalValue(goal.value, goal.unit);
  const window =
    // eslint-disable-next-line count/no-count-guard -- one day is worded "last 24 hours", not counted
    goal.days === 1 ? "last 24 hours" : plural(goal.days, ["last # day", "last # days"]);
  const atMost = goal.comparison === GoalComparison.AtMost;
  if (showsGoalWindow(goal, report, now))
    return atMost ? `Goal: at most ${value}, ${window}` : `Goal: at least ${value}, ${window}`;
  const shown = formatMediumDateRange(report.from, report.to);
  return atMost
    ? `Goal: at most ${value}, ${window}. This report shows ${shown}.`
    : `Goal: at least ${value}, ${window}. This report shows ${shown}.`;
}

/**
 * The note under a figure: the goal in force on its fact, else `fallback`, the consensus target.
 * While the goals are still being read, no note: the target would show and then change to the
 * goal.
 */
export function figureNote(
  goals: readonly GoalView[] | undefined,
  fact: GoalFact,
  report: ReportRange,
  now: number,
  fallback: string | undefined
): string | undefined {
  if (!goals) return undefined;
  const goal = activeGoalFor(goals, fact);
  return goal ? goalNote(goal, report, now) : fallback;
}
