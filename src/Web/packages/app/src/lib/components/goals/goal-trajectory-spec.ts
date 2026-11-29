import type { ReportResult } from "@nocturne/charts/core";

/** The longest range `rolling_figures` and `goals` read: the API refuses a longer one. */
export const MAX_TRAJECTORY_DAYS = 183;

const DAY_MS = 86_400_000;

/** The least time after now the chart shows, so the shaded part is wide enough to read. */
const LEAST_AHEAD_MS = 28 * DAY_MS;

/** The most time after now the chart shows: as long as the longest past it can show beside it. */
const MOST_AHEAD_MS = MAX_TRAJECTORY_DAYS * DAY_MS;

/** What a goal's trajectory is drawn from: the goal, its fact, the start of its first step and its due date. */
export interface GoalTrajectoryRequest {
  goalId: string;
  dataset: string;
  field: string;
  days: number;
  /** When the goal's first step came into force, in Unix milliseconds. */
  since: number;
  /** The goal's due date, a calendar date as `YYYY-MM-DD`, when it has one. */
  dueOn?: string;
}

/**
 * How long after `now` the chart's time axis runs: to the due instant, but no less than four weeks and no more than
 * the longest past the chart shows. A due date further ahead is past the end of the axis.
 */
export function trajectoryAhead(due: number | undefined, now: number): number {
  return Math.min(MOST_AHEAD_MS, Math.max((due ?? 0) - now, LEAST_AHEAD_MS));
}

export const TRAJECTORY_PANEL = "trajectory";
export const MEASURE_LAYER = "measure";
export const GOAL_LAYER = "goal";

/**
 * The custom report a goal's trajectory is: the goal's fact over its own number of days, at each week, as a line, and
 * the goal's steps over it; a goals layer chosen by its goal names that goal's fact too. The range ends at `now`. It
 * starts at the first step's start, or earlier where that leaves the past shorter than the time the chart shows after
 * now (`trajectoryAhead`) or shorter than one window, so the measured line is never a stub beside the shaded part. It
 * is cut to the longest range the datasets read. The due date is read as UTC here: the range needs it to the day only.
 */
export function goalTrajectorySpec(request: GoalTrajectoryRequest, now: number) {
  const earliest = now - MAX_TRAJECTORY_DAYS * DAY_MS;
  const due = request.dueOn ? Date.parse(`${request.dueOn}T00:00:00Z`) : undefined;
  const back = Math.max(request.days * DAY_MS, trajectoryAhead(due, now));
  const from = Math.max(earliest, Math.min(request.since, now - back));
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
                dataset: { name: "rolling_figures", source: request.dataset, windowDays: request.days, every: "week" },
                mark: "line",
                bindings: { x: "time", y: [request.field] },
              },
              {
                id: GOAL_LAYER,
                dataset: { name: "goals", goal: request.goalId, fact: { dataset: request.dataset, field: request.field } },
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
 * The run's result as the page's card shows it: the card has the heading, so the panel has none, and no line of its
 * range. Every colour stays the API's.
 */
export function forCard(report: ReportResult): ReportResult {
  return { ...report, panels: report.panels.map((panel) => ({ ...panel, title: undefined, context: undefined })) };
}
