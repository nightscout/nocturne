import {
  ChartColor,
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  type CustomReportRunResponse,
  type GoalProgress,
  type GoalView,
  type GoalsResponse,
} from "@nocturne/api-client";

export const DAY_MS = 86_400_000;
/** The instant the fixtures' run ended at. */
export const NOW = Date.UTC(2026, 10, 29, 12);
/** The person's calendar date at that instant. */
export const TODAY = "2026-11-29";
export const VIEWER = "11111111-1111-4111-8111-111111111111";
export const CLINICIAN = "22222222-2222-4222-8222-222222222222";

export function makeProgress(over: Partial<GoalProgress> = {}): GoalProgress {
  return {
    outcome: GoalOutcome.NotMet,
    met: false,
    value: 54,
    distance: -6,
    previousValue: 50,
    change: 4,
    period: { from: "2026-11-15T12:00:00Z", to: "2026-11-29T12:00:00Z" },
    previousPeriod: { from: "2026-11-01T12:00:00Z", to: "2026-11-15T12:00:00Z" },
    coverage: 96,
    previousOutcome: GoalOutcome.NotMet,
    previousCoverage: 95,
    ...over,
  };
}

/** A time in consensus range goal in force: at least 60%, a next step after a first step of 50% that was reached. */
export function makeGoal(over: Partial<GoalView> = {}): GoalView {
  const id = over.id ?? "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
  return {
    id,
    dataset: "glucose_statistics",
    field: "timeInRangePercent",
    label: "Time in consensus range",
    color: ChartColor.GlucoseInRange,
    scaleMax: 100,
    range: { low: 70, high: 180, variesOverDay: false },
    days: 14,
    comparison: GoalComparison.AtLeast,
    value: 60,
    unit: "%",
    state: GoalState.Active,
    createdAt: "2026-11-13T09:00:00Z",
    agreedAt: "2026-11-14T09:00:00Z",
    proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
    agreedBy: { subjectId: VIEWER, name: "Sam Reader" },
    record: [
      { kind: GoalEventKind.Agreed, subjectId: VIEWER, name: "Sam Reader", at: "2026-11-14T09:00:00Z" },
      { kind: GoalEventKind.Proposed, subjectId: CLINICIAN, name: "Dr. Lena Ortiz", at: "2026-11-13T09:00:00Z" },
    ],
    steps: [
      {
        goalId: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
        comparison: GoalComparison.AtLeast,
        value: 50,
        state: GoalState.Reached,
        agreedAt: "2026-08-10T09:00:00Z",
        endedAt: "2026-11-14T09:00:00Z",
        reachedAt: "2026-11-12T03:00:00Z",
      },
      { goalId: id, comparison: GoalComparison.AtLeast, value: 60, state: GoalState.Active, agreedAt: "2026-11-14T09:00:00Z" },
    ],
    progress: makeProgress(),
    canAccept: false,
    ...over,
  };
}

export function makeGoals(goals: GoalView[], over: Partial<GoalsResponse> = {}): GoalsResponse {
  return { goals, canSet: false, canPropose: false, ...over };
}

const time = () => ({ name: "time", label: "Time", kind: "time" });
/** The fact's field: in its own colour as the measure, and with no colour as a goal's value. */
const tir = (color?: string): { name: string; label: string; kind: string; unit: string; color?: string } => ({
  name: "timeInRangePercent",
  label: "Time in consensus range",
  kind: "percent",
  unit: "%",
  ...(color ? { color } : {}),
});

/**
 * The run of a goal's trajectory as the API answers it: time in range each week over 100 days, and the goal's two
 * steps, the first reached on 12 Nov.
 */
export function makeTrajectoryRun(over: { measured?: number[]; timeZone?: string } = {}): CustomReportRunResponse {
  const from = NOW - 100 * DAY_MS;
  const window = { from, to: NOW };
  const measured = over.measured ?? [41, 42, 44, 43, 45, 46, 47, 46, 48, 49, 48, 49, 51, 52, 54];
  return {
    errors: [],
    spec: { version: 1 },
    result: {
      spec: { version: 1 },
      units: "mg/dl",
      timeZone: over.timeZone ?? "UTC",
      summary: "",
      warnings: [],
      panels: [
        {
          id: "trajectory",
          kind: "chart",
          status: "ok",
          window,
          fields: [],
          rows: [],
          xKind: "time",
          summary: "Time in range each week, and the goal's steps.",
          tracks: [
            {
              id: "t1",
              height: 1,
              layers: [
                {
                  id: "measure",
                  title: "Time in consensus range",
                  mark: "line",
                  bindings: { x: "time", y: ["timeInRangePercent"] },
                  xKind: "time",
                  unit: "%",
                  side: "left",
                  status: "ok",
                  window,
                  fields: [time(), tir("glucose-in-range")],
                  rows: measured.map((value, i) => ({
                    time: NOW - (measured.length - 1 - i) * 7 * DAY_MS,
                    timeInRangePercent: value,
                  })),
                },
                {
                  id: "goal",
                  title: "Goals: Time in consensus range",
                  mark: "steps",
                  bindings: { start: "start", end: "end", y: ["timeInRangePercent"], reached: "reached" },
                  xKind: "time",
                  unit: "%",
                  side: "left",
                  status: "ok",
                  window,
                  fields: [
                    { name: "start", label: "Start", kind: "time" },
                    { name: "end", label: "End", kind: "time" },
                    tir(),
                    { name: "reached", label: "Reached", kind: "time" },
                  ],
                  rows: [
                    { start: from, end: NOW - 15 * DAY_MS, timeInRangePercent: 50, reached: NOW - 17 * DAY_MS },
                    { start: NOW - 15 * DAY_MS, end: NOW, timeInRangePercent: 60, reached: null },
                  ],
                },
              ],
            },
          ],
        },
      ],
    },
  };
}
