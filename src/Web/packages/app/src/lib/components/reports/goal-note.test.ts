import { afterEach, describe, expect, it } from "vitest";
import {
  FlagFactGlucose,
  GoalComparison,
  GoalState,
  GoalUncheckableReason,
  type GoalFactsResponse,
  type GoalView,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { formatMediumDateRange } from "#lib/utils/formatting.js";
import {
  activeGoalFor,
  figureNote,
  goalNote,
  STRIP_FACTS,
  type ReportRange,
} from "./goal-note.svelte.js";
import { makeGoal } from "./goal-fixtures.js";
import goalFacts from "./goal-facts.fixture.json" with { type: "json" };

/** Midday on 30 Nov 2026, in the browser's time zone. */
const NOW = new Date(2026, 10, 30, 12).getTime();

const range = (from: Date, to: Date, dayCount: number): ReportRange => ({ from, to, dayCount });

/** The default range: the last 14 days, today included. */
const LAST_14_DAYS = range(new Date(2026, 10, 17), new Date(2026, 10, 30, 23, 59, 59, 999), 14);

/** 14 days in the past: the goal's day count, but another window. */
const PAST_14_DAYS = range(new Date(2026, 9, 1), new Date(2026, 9, 14, 23, 59, 59, 999), 14);

const LAST_30_DAYS = range(new Date(2026, 9, 31), new Date(2026, 10, 30, 23, 59, 59, 999), 30);

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("goal notes", () => {
  it("states the goal and its window for the default range, which is the goal's window", () => {
    expect(goalNote(makeGoal({ value: 60, days: 14 }), LAST_14_DAYS, NOW)).toBe(
      "Goal: at least 60%, last 14 days"
    );
  });

  it("states the report's dates for a past range of the goal's days", () => {
    expect(goalNote(makeGoal({ value: 60, days: 14 }), PAST_14_DAYS, NOW)).toBe(
      `Goal: at least 60%, last 14 days. This report shows ${formatMediumDateRange(PAST_14_DAYS.from, PAST_14_DAYS.to)}.`
    );
    expect(formatMediumDateRange(PAST_14_DAYS.from, PAST_14_DAYS.to)).toMatch(/Oct/);
  });

  it("states the report's dates for a range of other days", () => {
    expect(
      goalNote(makeGoal({ comparison: GoalComparison.AtMost, value: 25 }), LAST_30_DAYS, NOW)
    ).toBe(
      `Goal: at most 25%, last 14 days. This report shows ${formatMediumDateRange(LAST_30_DAYS.from, LAST_30_DAYS.to)}.`
    );
  });

  it("states a 1-day goal as the last 24 hours", () => {
    const today = range(new Date(2026, 10, 30), new Date(2026, 10, 30, 23, 59, 59, 999), 1);
    expect(
      goalNote(
        makeGoal({ field: "timeBelow", comparison: GoalComparison.AtMost, value: 3, days: 1 }),
        today,
        NOW
      )
    ).toBe("Goal: at most 3%, last 24 hours");
  });

  it("states the stored value at its own precision, never rounded", () => {
    expect(
      goalNote(makeGoal({ comparison: GoalComparison.AtMost, value: 3.25 }), LAST_14_DAYS, NOW)
    ).toBe("Goal: at most 3.25%, last 14 days");
    expect(goalNote(makeGoal({ field: "tdd", value: 42.125, unit: "U" }), LAST_14_DAYS, NOW)).toBe(
      "Goal: at least 42.125 U, last 14 days"
    );
    expect(
      goalNote(makeGoal({ field: "readings", value: 2000, unit: undefined }), LAST_14_DAYS, NOW)
    ).toBe("Goal: at least 2,000, last 14 days");
  });

  it("states a glucose goal in mg/dL at its stored precision", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      goalNote(
        makeGoal({
          field: "mean",
          comparison: GoalComparison.AtMost,
          value: 154.5,
          unit: "mg/dL",
          glucose: FlagFactGlucose.Level,
        }),
        LAST_14_DAYS,
        NOW
      )
    ).toBe("Goal: at most 154.5 mg/dL, last 14 days");
  });

  it("converts a glucose goal to mmol/L for a mmol/L reader", () => {
    glucoseUnits.current = "mmol";
    expect(
      goalNote(
        makeGoal({
          field: "mean",
          comparison: GoalComparison.AtMost,
          value: 154,
          unit: "mg/dL",
          glucose: FlagFactGlucose.Level,
        }),
        LAST_14_DAYS,
        NOW
      )
    ).toBe("Goal: at most 8.5 mmol/L, last 14 days");
  });
});

describe("goal notes of a value the API does not say is glucose", () => {
  it("leaves it in its own unit for a mmol/L reader", () => {
    glucoseUnits.current = "mmol";

    expect(
      goalNote(makeGoal({ field: "mean", value: 154, unit: "mg/dL" }), LAST_14_DAYS, NOW)
    ).toBe("Goal: at least 154 mg/dL, last 14 days");
  });
});

describe("the goal of a figure", () => {
  const inRange = makeGoal();

  it("finds the active goal on the figure's fact", () => {
    expect(activeGoalFor([makeGoal({ field: "cv" }), inRange], STRIP_FACTS.timeInRange)).toBe(
      inRange
    );
  });

  it.each([
    GoalState.Proposed,
    GoalState.Reached,
    GoalState.Retired,
    GoalState.Declined,
    GoalState.Replaced,
  ])("finds no goal in the %s state", (state) => {
    expect(activeGoalFor([makeGoal({ state })], STRIP_FACTS.timeInRange)).toBeUndefined();
  });

  it.each([
    GoalUncheckableReason.MissingScope,
    GoalUncheckableReason.HistoryLimited,
    GoalUncheckableReason.UnknownFact,
  ])("finds no goal the reader cannot check (%s)", (uncheckable) => {
    expect(activeGoalFor([makeGoal({ uncheckable })], STRIP_FACTS.timeInRange)).toBeUndefined();
  });

  it("finds no goal on the same field of another dataset", () => {
    expect(
      activeGoalFor([makeGoal({ dataset: "other" })], STRIP_FACTS.timeInRange)
    ).toBeUndefined();
  });

  it("states the goal in place of the consensus target, and the target where there is no goal", () => {
    const goals: GoalView[] = [inRange];
    expect(figureNote(goals, STRIP_FACTS.timeInRange, LAST_14_DAYS, NOW, "Target: ≥70%")).toBe(
      "Goal: at least 60%, last 14 days"
    );
    expect(figureNote(goals, STRIP_FACTS.timeBelow, LAST_14_DAYS, NOW, "Target: <4%")).toBe(
      "Target: <4%"
    );
    expect(figureNote([], STRIP_FACTS.timeAbove, LAST_14_DAYS, NOW, undefined)).toBeUndefined();
  });

  it("states nothing while the goals are still being read", () => {
    expect(
      figureNote(undefined, STRIP_FACTS.timeInRange, LAST_14_DAYS, NOW, "Target: ≥70%")
    ).toBeUndefined();
  });
});

describe("the strip facts", () => {
  const facts = (goalFacts as GoalFactsResponse).facts.map((listed) => listed.fact);

  it.each(Object.entries(STRIP_FACTS))(
    "names %s as a period fact the API lists for goals",
    (_, strip) => {
      const fact = facts.find((f) => f.dataset === strip.dataset && f.field.name === strip.field);
      expect(fact, `${strip.dataset}.${strip.field}`).toBeDefined();
      expect(fact?.kind).toBe("period");
    }
  );

  it("measures the time figures against the consensus range, as the strip does", () => {
    for (const strip of [STRIP_FACTS.timeInRange, STRIP_FACTS.timeBelow, STRIP_FACTS.timeAbove])
      expect(facts.find((f) => f.field.name === strip.field)?.range).toBe("consensus");
  });
});
