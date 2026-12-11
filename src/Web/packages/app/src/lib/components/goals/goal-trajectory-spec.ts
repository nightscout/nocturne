import type { ReportResult } from "@nocturne/charts/core";
import type { GoalView } from "@nocturne/api-client";

/** The longest range `rolling_figures` and `goals` read: the API refuses a longer one. */
export const MAX_TRAJECTORY_DAYS = 183;

const DAY_MS = 86_400_000;

/** The least time before and after now the chart shows, so each part is wide enough to read. */
const LEAST_SPAN_MS = 28 * DAY_MS;

/** What a goal's trajectory is drawn from: the goal, its fact and the start of its first step. */
export interface GoalTrajectoryRequest {
  goalId: string;
  dataset: string;
  field: string;
  days: number;
  /** When the goal's first step came into force, in Unix milliseconds. */
  since: number;
}

/**
 * The request for a goal's trajectory: the goal's own fact and days, from the start of its first
 * step.
 */
export function trajectoryRequest(
  goal: Pick<GoalView, "id" | "dataset" | "field" | "days" | "steps" | "agreedAt" | "createdAt">
): GoalTrajectoryRequest {
  return {
    goalId: goal.id,
    dataset: goal.dataset,
    field: goal.field,
    days: goal.days,
    since: Date.parse(goal.steps[0]?.agreedAt ?? goal.agreedAt ?? goal.createdAt),
  };
}

/**
 * How long after `now` the chart's time axis runs: to the due instant, but no less than four weeks,
 * and no more than `past`, the time the chart shows before now. So the measured part is never the
 * smaller part, and a due date further ahead is past the end of the axis.
 */
export function trajectoryAhead(due: number | undefined, now: number, past: number): number {
  return Math.min(past, Math.max((due ?? 0) - now, LEAST_SPAN_MS));
}

export const TRAJECTORY_PANEL = "trajectory";
export const MEASURE_LAYER = "measure";
export const GOAL_LAYER = "goal";

/**
 * The custom report a goal's trajectory is: the goal's fact over its own number of days, at each
 * week, as a line, and the goal's steps over it; a goals layer chosen by its goal names that goal's
 * fact too. The range ends at `now`. It starts one window of the goal's days before the first
 * step's start, where the first figure the goal was judged on begins: the time before that is not
 * the goal's, and an axis that reaches further back is mostly empty. It is at least four weeks
 * long, and cut to the longest range the datasets read.
 */
export function goalTrajectorySpec(request: GoalTrajectoryRequest, now: number) {
  const earliest = now - MAX_TRAJECTORY_DAYS * DAY_MS;
  const from = Math.max(
    earliest,
    Math.min(request.since - request.days * DAY_MS, now - LEAST_SPAN_MS)
  );
  return {
    version: 1,
    range: { from: new Date(from).toISOString(), to: new Date(now).toISOString() },
    panels: [
      {
        id: TRAJECTORY_PANEL,
        kind: "chart",
        tracks: [
          {
            layers: [
              {
                id: MEASURE_LAYER,
                dataset: {
                  name: "rolling_figures",
                  source: request.dataset,
                  windowDays: request.days,
                  every: "week",
                },
                mark: "line",
                bindings: { x: "time", y: [request.field] },
              },
              {
                id: GOAL_LAYER,
                dataset: {
                  name: "goals",
                  goal: request.goalId,
                  fact: { dataset: request.dataset, field: request.field },
                },
                mark: "steps",
                bindings: { start: "start", end: "end", y: [request.field], reached: "reached" },
              },
            ],
          },
        ],
      },
    ],
  };
}

/**
 * The run's result as the page's card shows it: the card has the heading, so the panel has none,
 * and no line of its range. Every colour stays the API's.
 */
export function forCard(report: ReportResult): ReportResult {
  return {
    ...report,
    panels: report.panels.map((panel) => ({ ...panel, title: undefined, context: undefined })),
  };
}
