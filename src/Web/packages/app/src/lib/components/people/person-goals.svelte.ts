import {
  GoalUncheckableReason,
  TenantOverviewGoalsState,
  type GoalView,
  type TenantOverviewGoals,
  type TenantOverviewItem,
} from "@nocturne/api-client";
import { formatNumber } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";

/** What the Goals cell of a person states. */
export type GoalsCount =
  | { kind: "absent" }
  | { kind: "loading" }
  | { kind: "failed" }
  | { kind: "none" }
  | { kind: "not-judged"; notJudged: number }
  | { kind: "counted"; met: number; judged: number; notJudged: number };

/**
 * The met count of a person's goals, as the API counted it. A goal with no judgement is in neither
 * number.
 */
export function goalsCount(goals: TenantOverviewGoals | undefined | null): GoalsCount {
  if (!goals) return { kind: "absent" };
  if (goals.state === TenantOverviewGoalsState.Pending) return { kind: "loading" };
  if (goals.state === TenantOverviewGoalsState.Failed) return { kind: "failed" };
  if ((goals.goals?.length ?? 0) === 0) return { kind: "none" };
  const judged = goals.judged ?? 0;
  const notJudged = goals.notJudged ?? 0;
  return judged === 0
    ? { kind: "not-judged", notJudged }
    : { kind: "counted", met: goals.met ?? 0, judged, notJudged };
}

/** How many goals have no judgement, as words. */
export function notJudgedLabel(count: number): string {
  return plural(count, ["# goal is not judged", "# goals are not judged"]);
}

/** The met count as a sentence: "1 of 2 goals met. 1 goal is not judged." */
export function goalsCountLabel(count: Extract<GoalsCount, { kind: "counted" }>): string {
  const met = `${formatNumber(count.met)} of ${plural(count.judged, ["# goal met", "# goals met"])}.`;
  return count.notJudged > 0 ? `${met} ${notJudgedLabel(count.notJudged)}.` : met;
}

/**
 * Said with a count that sits beside the figures of a review period: the count does not follow that
 * period.
 */
export function ownDaysNote(): string {
  return "Each goal uses its own number of days, not the period of this list.";
}

/** Whether the API is still reading the figures of the person's goals, so a page reads again soon. */
export function goalsPending(
  person: Pick<TenantOverviewItem, "goals"> | undefined | null
): boolean {
  return person?.goals?.state === TenantOverviewGoalsState.Pending;
}

/**
 * The rows a list shows. Where goals are wanted and the rows were read without them, each person
 * carries the pending goals the API gives for a goal it is still reading, so its goals cell loads
 * in place of stating it has nothing.
 */
export function rowsForGoals(
  rows: TenantOverviewItem[],
  wanted: boolean,
  readWithGoals: boolean
): TenantOverviewItem[] {
  if (!wanted || readWithGoals) return rows;
  return rows.map((person) => ({
    ...person,
    goals: { state: TenantOverviewGoalsState.Pending },
  }));
}

/**
 * Whether the 24-hour limit keeps the reader from every one of the goals, so the reason is stated
 * once.
 */
export function allHistoryLimited(goals: GoalView[]): boolean {
  return (
    goals.length > 0 &&
    goals.every((goal) => goal.uncheckable === GoalUncheckableReason.HistoryLimited)
  );
}
