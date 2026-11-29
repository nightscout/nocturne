import type { ReportResult } from "@nocturne/charts/core";

/** The longest range `rolling_figures` and `goals` read: the API refuses a longer one. */
export const MAX_TRAJECTORY_DAYS = 183;

const DAY_MS = 86_400_000;

/** The least time after now the chart shows, so the shaded part is wide enough to read. */
const LEAST_AHEAD_MS = 28 * DAY_MS;

/** What a goal's trajectory is drawn from: the goal, its fact, the start of its first step and its due date. */
export interface GoalTrajectoryRequest {
  goalId: string;
  dataset: string;
  field: string;
  days: number;
  /** When the goal's first step came into force, in Unix milliseconds. */
  since: number;
  /** The start of the goal's due date, in Unix milliseconds, when it has one. */
  dueOn?: number;
}

/** Where the chart's time axis ends: the due date, or four weeks after `now` when that is later or there is none. */
export function trajectoryEnd(dueOn: number | undefined, now: number): number {
  return Math.max(dueOn ?? 0, now + LEAST_AHEAD_MS);
}

export const TRAJECTORY_PANEL = "trajectory";
export const MEASURE_LAYER = "measure";
export const GOAL_LAYER = "goal";

/**
 * The custom report a goal's trajectory is: the goal's fact over its own number of days, at each week, as a line, and
 * the goal's steps over it; a goals layer chosen by its goal names that goal's fact too. The range ends at `now`. It
 * starts at the first step's start, or earlier where that leaves the past shorter than the time the chart shows after
 * now (`trajectoryEnd`) or shorter than one window, so the measured line is not a stub beside the shaded part. It is
 * cut to the longest range the datasets read.
 */
export function goalTrajectorySpec(request: GoalTrajectoryRequest, now: number) {
  const earliest = now - MAX_TRAJECTORY_DAYS * DAY_MS;
  const back = Math.max(request.days * DAY_MS, trajectoryEnd(request.dueOn, now) - now);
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
 * The run's result as the page's card shows it. The card has the heading, so the panel has none, and no line of its
 * range. The ink is the page's: the goal's steps in foreground ink, whatever the fact's colour, so the goal is
 * the same mark here as the pin on the strip; and the line of a fact with no colour of its own in muted ink, so it is
 * not the goal's.
 */
export function inGoalInk(report: ReportResult): ReportResult {
  return {
    ...report,
    panels: report.panels.map((panel) => ({
      ...panel,
      title: undefined,
      context: undefined,
      tracks: panel.tracks.map((track) => ({
        ...track,
        layers: track.layers.map((layer) => {
          if (layer.id === GOAL_LAYER)
            return { ...layer, color: undefined, fields: layer.fields.map((field) => ({ ...field, color: undefined })) };
          if (layer.id === MEASURE_LAYER)
            return { ...layer, fields: layer.fields.map((field) => ({ ...field, color: field.color ?? "muted-foreground" })) };
          return layer;
        }),
      })),
    })),
  };
}
