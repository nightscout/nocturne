import {
  ChartColor,
  DiabetesPopulation,
  FlagFactGlucose,
  GoalAcceptRefusal,
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalFigureData,
  type CustomReportRunResponse,
  type GoalFact,
  type GoalFactsResponse,
  type GoalFigure,
  type GoalProgress,
  type GoalView,
  type GoalsResponse,
} from "@nocturne/api-client";

export const DAY_MS = 86_400_000;
/** The instant the fixtures' run ended at. */
export const NOW = Date.UTC(2026, 10, 29, 12);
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

/**
 * A time in consensus range goal in force: at least 60%, a next step after a first step of 50% that
 * was reached.
 */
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
    glucose: FlagFactGlucose.None,
    state: GoalState.Active,
    createdAt: "2026-11-13T09:00:00Z",
    agreedAt: "2026-11-14T09:00:00Z",
    proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
    agreedBy: { subjectId: VIEWER, name: "Sam Reader" },
    record: [
      {
        kind: GoalEventKind.Agreed,
        subjectId: VIEWER,
        name: "Sam Reader",
        at: "2026-11-14T09:00:00Z",
      },
      {
        kind: GoalEventKind.Proposed,
        subjectId: CLINICIAN,
        name: "Dr. Lena Ortiz",
        at: "2026-11-13T09:00:00Z",
      },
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
      {
        goalId: id,
        comparison: GoalComparison.AtLeast,
        value: 60,
        state: GoalState.Active,
        agreedAt: "2026-11-14T09:00:00Z",
      },
    ],
    progress: makeProgress(),
    canAccept: false,
    cannotAccept: GoalAcceptRefusal.NotProposed,
    overdue: false,
    ...over,
  };
}

export function makeGoals(goals: GoalView[], over: Partial<GoalsResponse> = {}): GoalsResponse {
  return { goals, canSet: false, canPropose: false, ...over };
}

const time = () => ({ name: "time", label: "Time", kind: "time" });
/** The fact's field, in the fact's colour: the measure's line and the goal's steps both carry it. */
const tir = (
  color?: string
): { name: string; label: string; kind: string; unit: string; color?: string } => ({
  name: "timeInRangePercent",
  label: "Time in consensus range",
  kind: "percent",
  unit: "%",
  ...(color ? { color } : {}),
});

/**
 * The run of a goal's trajectory as the API answers it: time in range each week over 100 days, and
 * the goal's two steps, the first reached on 12 Nov.
 */
export function makeTrajectoryRun(
  over: { measured?: number[]; timeZone?: string } = {}
): CustomReportRunResponse {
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
                  bindings: {
                    start: "start",
                    end: "end",
                    y: ["timeInRangePercent"],
                    reached: "reached",
                  },
                  xKind: "time",
                  unit: "%",
                  side: "left",
                  status: "ok",
                  window,
                  fields: [
                    { name: "start", label: "Start", kind: "time" },
                    { name: "end", label: "End", kind: "time" },
                    tir("glucose-in-range"),
                    { name: "reached", label: "Reached", kind: "time" },
                  ],
                  rows: [
                    {
                      start: from,
                      end: NOW - 15 * DAY_MS,
                      timeInRangePercent: 50,
                      reached: NOW - 17 * DAY_MS,
                    },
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

function fact(
  name: string,
  label: string,
  unit: string,
  scopes: string[],
  permitted = true,
  [section, group]: [string, string] = ["glucose", "ranges"]
): GoalFact {
  return {
    section,
    group,
    fact: {
      dataset: "glucose_statistics",
      field: {
        name,
        label,
        kind: unit === "%" ? "percent" : "number",
        unit,
        description: label,
        permitted,
        setting: false,
      },
      kind: "period",
      scopes,
      maxDays: 90,
      glucose: unit === "mg/dL" ? FlagFactGlucose.Level : FlagFactGlucose.None,
    },
  };
}

/**
 * The goal facts as the API answers them: the two consensus sets, and six period facts. The reader
 * holds no `therapy.read`, so time in own range is not permitted.
 */
export function makeFacts(over: Partial<GoalFactsResponse> = {}): GoalFactsResponse {
  const general = ["glucose.read", "reports.read"];
  const at = (field: string, comparison: GoalComparison, value: number) => ({
    dataset: "glucose_statistics",
    field,
    days: 14,
    comparison,
    value,
  });
  return {
    presets: [
      {
        id: "consensus-2019",
        source: "International consensus on time in range, 2019",
        population: DiabetesPopulation.Type1Adult,
        goals: [
          at("timeInRangePercent", GoalComparison.AtLeast, 70),
          at("timeBelow", GoalComparison.AtMost, 4),
          at("timeAbove", GoalComparison.AtMost, 25),
          at("cv", GoalComparison.AtMost, 36),
        ],
      },
      {
        id: "consensus-2019-older-or-high-risk",
        source: "International consensus on time in range, 2019: older or high-risk adults",
        population: DiabetesPopulation.Elderly,
        goals: [
          at("timeInRangePercent", GoalComparison.AtLeast, 50),
          at("timeBelow", GoalComparison.AtMost, 1),
        ],
      },
    ],
    facts: [
      fact("timeInRangePercent", "Time in consensus range", "%", general),
      fact("timeBelow", "Time below consensus range", "%", general),
      fact("timeAbove", "Time above consensus range", "%", general),
      fact("cv", "CV", "%", general, true, ["glucose", "statistics"]),
      fact("mean", "Mean glucose", "mg/dL", general, true, ["glucose", "statistics"]),
      fact("timeInOwnRange", "Time in own range", "%", [...general, "therapy.read"], false),
    ],
    otherGroupPresets: [],
    historyLimited: false,
    ...over,
  };
}

/**
 * A fact's figure as the API answers it for the editor's preview: time in consensus range, 54% over
 * 14 days.
 */
export function makeFigure(over: Partial<GoalFigure> = {}): GoalFigure {
  return {
    dataset: "glucose_statistics",
    field: "timeInRangePercent",
    days: 14,
    label: "Time in consensus range",
    unit: "%",
    glucose: FlagFactGlucose.None,
    color: ChartColor.GlucoseInRange,
    scaleMax: 100,
    range: { low: 70, high: 180, variesOverDay: false },
    value: 54,
    period: { from: "2026-11-15T12:00:00Z", to: "2026-11-29T12:00:00Z" },
    data: GoalFigureData.Enough,
    coverage: 96,
    ...over,
  };
}
