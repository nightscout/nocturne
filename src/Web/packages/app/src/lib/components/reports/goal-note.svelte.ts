import { GoalComparison, GoalState, type GoalView } from "@nocturne/api-client";
import { factValue } from "#lib/components/people/flag-rule-text.svelte.js";
import { plural } from "#lib/utils/plural.js";

/** A figure's fact in the reports engine, by the dataset and field a goal names. */
export interface GoalFact {
  readonly dataset: string;
  readonly field: string;
}

const GLUCOSE_STATISTICS = "glucose_statistics";

/**
 * The facts behind the figure strips' glucose figures. The `glucose_statistics` dataset computes each as range
 * analytics does, so a goal on one is a goal on the figure. The estimated A1c has none: its fact, GMI, is another
 * formula.
 */
export const STRIP_FACTS = {
  timeInRange: { dataset: GLUCOSE_STATISTICS, field: "timeInRangePercent" },
  timeBelow: { dataset: GLUCOSE_STATISTICS, field: "timeBelow" },
  timeAbove: { dataset: GLUCOSE_STATISTICS, field: "timeAbove" },
  cv: { dataset: GLUCOSE_STATISTICS, field: "cv" },
  mean: { dataset: GLUCOSE_STATISTICS, field: "mean" },
} as const satisfies Record<string, GoalFact>;

/**
 * The goal in force on `fact` that the reader can check. A goal the API marks uncheckable (a missing scope, or a reader
 * limited to 24 hours) is one whose figure the reader cannot see, so it gives no note.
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
 * A goal as the note under its figure: its terms and its window, and the report's days where they differ. It states the
 * goal only; whether the goal is met is the API's judgement over the goal's own window, never the report's range.
 */
export function goalNote(goal: GoalView, reportDays: number): string {
  const value = factValue(goal.value, goal.unit);
  const window = plural(goal.days, ["# day", "# days"]);
  const atMost = goal.comparison === GoalComparison.AtMost;
  if (goal.days === reportDays)
    return atMost ? `Goal: at most ${value}, last ${window}` : `Goal: at least ${value}, last ${window}`;
  const shown = plural(reportDays, ["# day", "# days"]);
  return atMost
    ? `Goal: at most ${value}, last ${window}. This report shows ${shown}.`
    : `Goal: at least ${value}, last ${window}. This report shows ${shown}.`;
}

/** The note under a figure: the goal in force on its fact, else `fallback`, the consensus target. */
export function figureNote(
  goals: readonly GoalView[],
  fact: GoalFact,
  reportDays: number,
  fallback: string | undefined
): string | undefined {
  const goal = activeGoalFor(goals, fact);
  return goal ? goalNote(goal, reportDays) : fallback;
}
