import { afterEach, describe, expect, it } from "vitest";
import { GoalComparison, GoalState, GoalUncheckableReason, type GoalView } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { activeGoalFor, figureNote, goalNote, STRIP_FACTS } from "./goal-note.svelte.js";
import { makeGoal } from "./goal-fixtures.js";

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("goal notes", () => {
  it("states the goal and its window when the report covers the same days", () => {
    expect(goalNote(makeGoal({ value: 60, days: 14 }), 14)).toBe("Goal: at least 60%, last 14 days");
  });

  it("says the report covers other days than the goal", () => {
    expect(goalNote(makeGoal({ value: 60, days: 14 }), 30)).toBe(
      "Goal: at least 60%, last 14 days. This report shows 30 days."
    );
  });

  it("says the report covers other days than an at-most goal", () => {
    expect(goalNote(makeGoal({ comparison: GoalComparison.AtMost, value: 25, days: 30 }), 1)).toBe(
      "Goal: at most 25%, last 30 days. This report shows 1 day."
    );
  });

  it("states an at-most goal and a one-day window", () => {
    expect(
      goalNote(makeGoal({ field: "timeBelow", comparison: GoalComparison.AtMost, value: 3, days: 1 }), 1)
    ).toBe("Goal: at most 3%, last 1 day");
  });

  it("states a glucose goal in mg/dL", () => {
    glucoseUnits.current = "mg/dl";
    expect(goalNote(makeGoal({ field: "mean", comparison: GoalComparison.AtMost, value: 154, unit: "mg/dL" }), 14)).toBe(
      "Goal: at most 154 mg/dL, last 14 days"
    );
  });

  it("converts a glucose goal to mmol/L for a mmol/L reader", () => {
    glucoseUnits.current = "mmol";
    expect(goalNote(makeGoal({ field: "mean", comparison: GoalComparison.AtMost, value: 154, unit: "mg/dL" }), 14)).toBe(
      "Goal: at most 8.5 mmol/L, last 14 days"
    );
  });
});

describe("the goal of a figure", () => {
  const inRange = makeGoal();

  it("finds the active goal on the figure's fact", () => {
    expect(activeGoalFor([makeGoal({ field: "cv" }), inRange], STRIP_FACTS.timeInRange)).toBe(inRange);
  });

  it.each([GoalState.Proposed, GoalState.Reached, GoalState.Retired, GoalState.Declined, GoalState.Replaced])(
    "finds no goal in the %s state",
    (state) => {
      expect(activeGoalFor([makeGoal({ state })], STRIP_FACTS.timeInRange)).toBeUndefined();
    }
  );

  it("finds no goal the reader cannot check", () => {
    const hidden = makeGoal({ uncheckable: GoalUncheckableReason.MissingScope, missingScope: "glucose.read" });
    expect(activeGoalFor([hidden], STRIP_FACTS.timeInRange)).toBeUndefined();
  });

  it("finds no goal on the same field of another dataset", () => {
    expect(activeGoalFor([makeGoal({ dataset: "other" })], STRIP_FACTS.timeInRange)).toBeUndefined();
  });

  it("states the goal in place of the consensus target, and the target where there is no goal", () => {
    const goals: GoalView[] = [inRange];
    expect(figureNote(goals, STRIP_FACTS.timeInRange, 14, "Target: ≥70%")).toBe("Goal: at least 60%, last 14 days");
    expect(figureNote(goals, STRIP_FACTS.timeBelow, 14, "Target: <4%")).toBe("Target: <4%");
    expect(figureNote([], STRIP_FACTS.timeAbove, 14, undefined)).toBeUndefined();
  });

  it("names each strip fact by the glucose statistics dataset", () => {
    expect(Object.values(STRIP_FACTS).map((f) => `${f.dataset}.${f.field}`)).toEqual([
      "glucose_statistics.timeInRangePercent",
      "glucose_statistics.timeBelow",
      "glucose_statistics.timeAbove",
      "glucose_statistics.cv",
      "glucose_statistics.mean",
    ]);
  });
});
