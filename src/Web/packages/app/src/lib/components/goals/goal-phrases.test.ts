import { afterEach, describe, expect, it } from "vitest";
import {
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalUncheckableReason,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { formatMediumDate } from "#lib/utils/formatting.js";
import { CLINICIAN, VIEWER, makeGoal, makeProgress } from "./goal-fixtures.js";
import {
  changeLine,
  endedLine,
  figureParts,
  goalRule,
  isJudged,
  measureName,
  measureValue,
  pinLabel,
  reachedLine,
  recordLine,
  standing,
  uncheckableLine,
} from "./goal-phrases.svelte.js";

const mean = () =>
  makeGoal({
    field: "mean",
    label: "Mean glucose",
    unit: "mg/dL",
    range: undefined,
    color: undefined,
    scaleMax: 250,
    comparison: GoalComparison.AtMost,
    value: 162,
  });

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("a goal's value in words", () => {
  it("keeps one place for a percent under 10 that is not whole, and none otherwise", () => {
    expect(measureValue({ unit: "%" }, 2.8)).toBe("2.8%");
    expect(measureValue({ unit: "%" }, 4)).toBe("4%");
    expect(measureValue({ unit: "%" }, 54.4)).toBe("54%");
    expect(figureParts({ unit: "%" }, 2.8)).toEqual({ value: "2.8", unit: "%" });
    expect(figureParts({ unit: "%" }, 54.4)).toEqual({ value: "54", unit: "%" });
  });

  it("writes a glucose value in the reader's unit", () => {
    expect(measureValue({ unit: "mg/dL" }, 162)).toBe("162 mg/dL");
    expect(figureParts({ unit: "mg/dL" }, 162)).toEqual({ value: "162", unit: "mg/dL" });
    glucoseUnits.current = "mmol";
    expect(measureValue({ unit: "mg/dL" }, 162)).toBe("9 mmol/L");
    expect(figureParts({ unit: "mg/dL" }, 162)).toEqual({ value: "9", unit: "mmol/L" });
  });

  it("writes any other unit after the number, and no unit for a fact without one", () => {
    expect(measureValue({ unit: "U" }, 42)).toBe("42 U");
    expect(measureValue({ unit: undefined }, 42)).toBe("42");
    expect(figureParts({ unit: undefined }, 42)).toEqual({ value: "42", unit: "" });
  });

  it("states the rule, with the due date when there is one", () => {
    expect(goalRule(makeGoal())).toBe("At least 60%");
    expect(goalRule(makeGoal({ comparison: GoalComparison.AtMost, value: 4, dueOn: "2027-03-01" }))).toBe(
      "At most 4% by " + formatMediumDate("2027-03-01")
    );
  });
});

describe("a goal's measure in words", () => {
  it("names the glucose the fact counts, in the reader's unit", () => {
    expect(measureName(makeGoal())).toBe("Time in consensus range, 70-180 mg/dL");
    expect(measureName(makeGoal({ label: "Time below range", range: { high: 70, variesOverDay: false } }))).toBe(
      "Time below range, under 70 mg/dL"
    );
    expect(measureName(makeGoal({ label: "Time above range", range: { low: 180, variesOverDay: false } }))).toBe(
      "Time above range, over 180 mg/dL"
    );
    glucoseUnits.current = "mmol";
    expect(measureName(makeGoal())).toBe("Time in consensus range, 3.9-10 mmol/L");
  });

  it("says that an own range that changes during the day is given by its widest limits", () => {
    const goal = makeGoal({ label: "Time in own range", range: { low: 80, high: 160, variesOverDay: true } });
    expect(measureName(goal)).toBe("Time in own range, 80-160 mg/dL at the widest limits");
  });

  it("is the label alone for a fact that counts no glucose range", () => {
    expect(measureName(makeGoal({ label: "CV", range: undefined }))).toBe("CV");
  });
});

describe("where a goal stands", () => {
  it("states the distance below or above the goal, in points for a percent", () => {
    expect(standing(makeGoal())).toBe("6 points below the goal.");
    expect(
      standing(makeGoal({ comparison: GoalComparison.AtMost, value: 36, progress: makeProgress({ value: 37, distance: 1 }) }))
    ).toBe("1 point above the goal.");
  });

  it("states a glucose distance and change in the reader's unit", () => {
    const goal = { ...mean(), progress: makeProgress({ value: 171, distance: 9, change: -18 }) };
    expect(standing(goal)).toBe("9 mg/dL above the goal.");
    expect(changeLine(goal)).toBe("Down 18 mg/dL from the previous 14 days.");
    glucoseUnits.current = "mmol";
    expect(standing(goal)).toBe("0.5 mmol/L above the goal.");
  });

  it("states a distance and change in any other unit, and with no unit", () => {
    const progress = makeProgress({ value: 50, distance: 8, change: 3 });
    expect(standing(makeGoal({ unit: "U", progress }))).toBe("8 U above the goal.");
    expect(changeLine(makeGoal({ unit: "U", progress }))).toBe("Up 3 U from the previous 14 days.");
    expect(standing(makeGoal({ unit: undefined, progress }))).toBe("8 above the goal.");
    expect(changeLine(makeGoal({ unit: undefined, progress: makeProgress({ change: 0 }) }))).toBe(
      "No change from the previous 14 days."
    );
  });

  it("says met, and no more, for a goal that is met", () => {
    const progress = makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64, distance: 4 });
    expect(standing(makeGoal({ progress }))).toBe("Met.");
  });

  it("says not met for a figure with no distance", () => {
    expect(standing(makeGoal({ progress: makeProgress({ distance: undefined }) }))).toBe("Not met.");
  });

  it("states too little data with the coverage the API gives, and no data", () => {
    expect(standing(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: 41 }) }))).toBe(
      "Too little data. The sensor data covers 41% of the last 14 days."
    );
    expect(
      standing(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: undefined }) }))
    ).toBe("Too little data in the last 14 days.");
    expect(standing(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.NoData, value: undefined }) }))).toBe(
      "No data in the last 14 days."
    );
  });

  it("is empty for a goal with no progress or no figure", () => {
    expect(standing(makeGoal({ progress: undefined }))).toBe("");
    expect(changeLine(makeGoal({ progress: undefined }))).toBe("");
    expect(changeLine(makeGoal({ progress: makeProgress({ value: undefined }) }))).toBe("");
  });
});

describe("a goal's change from the previous period", () => {
  it("states the change in points for a percent", () => {
    expect(changeLine(makeGoal())).toBe("Up 4 points from the previous 14 days.");
  });

  it("states that there is nothing to compare when the previous period had too little data or none", () => {
    for (const previousOutcome of [GoalOutcome.TooLittleData, GoalOutcome.NoData])
      expect(changeLine(makeGoal({ progress: makeProgress({ change: undefined, previousOutcome }) }))).toBe(
        "The previous 14 days had too little data to compare."
      );
  });

  it("is empty when the API gives no change", () => {
    expect(changeLine(makeGoal({ progress: makeProgress({ change: undefined }) }))).toBe("");
  });
});

describe("what the page states for a goal", () => {
  it("states when the goal was reached, and nothing when it was not", () => {
    const reachedAt = "2026-11-12T03:00:00Z";
    expect(reachedLine({ reachedAt })).toBe("Reached " + formatMediumDate(reachedAt) + ".");
    expect(reachedLine({ reachedAt: undefined })).toBeNull();
  });

  it("states why a reader gets no progress", () => {
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.HistoryLimited })).toBe(
      "24 hours only. Progress over a period is not available."
    );
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.MissingScope, missingScope: "glucose.read" })).toBe(
      'Your access does not include "View glucose readings". Progress is not available.'
    );
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.MissingScope, missingScope: "not.a.scope" })).toBe(
      "Your access does not include this data. Progress is not available."
    );
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.MissingScope })).toBe(
      "Your access does not include this data. Progress is not available."
    );
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.UnknownFact })).toBe(
      "Nocturne cannot measure this goal. Progress is not available."
    );
    expect(uncheckableLine({})).toBeNull();
  });

  it("judges only a goal in force whose figure the API found met or not met", () => {
    expect(isJudged(makeGoal())).toBe(true);
    expect(isJudged(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.Met, met: true }) }))).toBe(true);
    expect(isJudged(makeGoal({ state: GoalState.Proposed }))).toBe(false);
    expect(isJudged(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData, met: true }) }))).toBe(false);
    expect(isJudged(makeGoal({ progress: undefined }))).toBe(false);
  });

  it("states the goal's rule in each line, and names the reader as You and another member by name", () => {
    const at = "2026-11-14T09:00:00Z";
    const goal = makeGoal({ dueOn: "2027-03-01" });
    const rule = "at least 60% by " + formatMediumDate("2027-03-01");
    const line = (entry: Parameters<typeof recordLine>[1]) => recordLine(goal, entry, VIEWER);

    expect(line({ kind: GoalEventKind.Agreed, subjectId: VIEWER, name: "Sam Reader", at })).toBe(`You agreed to ${rule}.`);
    expect(line({ kind: GoalEventKind.Proposed, subjectId: CLINICIAN, name: "Dr. Lena Ortiz", at })).toBe(
      `Dr. Lena Ortiz proposed ${rule}.`
    );
    expect(recordLine(goal, { kind: GoalEventKind.Set, subjectId: VIEWER, name: "Sam Reader", at }, undefined)).toBe(
      `Sam Reader set ${rule}.`
    );
    expect(line({ kind: GoalEventKind.Declined, subjectId: VIEWER, at })).toBe(`You declined ${rule}.`);
    expect(line({ kind: GoalEventKind.Retired, at })).toBe(`A person whose account was deleted retired ${rule}.`);
    expect(line({ kind: GoalEventKind.Replaced, subjectId: VIEWER, at })).toBe(
      `You replaced ${rule} with a next step.`
    );
  });

  it("states a reached entry with the rule and no due date: the date is the entry's own", () => {
    const goal = makeGoal({ dueOn: "2027-03-01" });
    expect(recordLine(goal, { kind: GoalEventKind.Reached, at: "2026-11-14T09:00:00Z" }, VIEWER)).toBe(
      "Reached at least 60%."
    );
  });

  it("states how a past goal ended", () => {
    const endedAt = "2026-11-14T09:00:00Z";
    const on = formatMediumDate(endedAt);
    expect(endedLine({ state: GoalState.Reached, endedAt })).toBe("Reached and replaced " + on + ".");
    expect(endedLine({ state: GoalState.Retired, endedAt })).toBe("Retired " + on + ".");
    expect(endedLine({ state: GoalState.Declined, endedAt })).toBe("Declined " + on + ".");
    expect(endedLine({ state: GoalState.Replaced, endedAt })).toBe("Replaced " + on + ".");
    expect(endedLine({ state: GoalState.Retired })).toBe("Retired.");
  });

  it("says the bar and its pin for a screen reader, with a judgement only where the page states one", () => {
    expect(pinLabel(makeGoal())).toBe("54%. Goal: at least 60%. Not met.");
    expect(pinLabel(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64 }) }))).toBe(
      "64%. Goal: at least 60%. Met."
    );
    expect(
      pinLabel(makeGoal({ state: GoalState.Proposed, comparison: GoalComparison.AtMost, value: 30, dueOn: "2027-04-01" }))
    ).toBe("Goal: at most 30% by " + formatMediumDate("2027-04-01") + ". Proposed. Not in force.");
    expect(pinLabel(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData }) }))).toBe(
      "54%. Goal: at least 60%."
    );
    expect(pinLabel(makeGoal({ progress: undefined }))).toBe("Goal: at least 60%.");
  });
});
