import { FlagFactGlucose, GoalComparison, GoalState, type GoalView } from "@nocturne/api-client";

/** An active goal of at least 60% time in range over 14 days, which the reader can check. */
export function makeGoal(overrides: Partial<GoalView> = {}): GoalView {
  return {
    id: "0193b6a0-0000-7000-8000-0000000000a1",
    dataset: "glucose_statistics",
    field: "timeInRangePercent",
    days: 14,
    comparison: GoalComparison.AtLeast,
    value: 60,
    unit: "%",
    glucose: FlagFactGlucose.None,
    state: GoalState.Active,
    createdAt: "2026-11-01T00:00:00Z",
    record: [],
    steps: [],
    canAccept: false,
    label: "Time in consensus range",
    overdue: false,
    ...overrides,
  };
}
