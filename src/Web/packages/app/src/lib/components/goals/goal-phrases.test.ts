import { afterEach, describe, expect, it, vi } from "vitest";

// West of UTC, where a calendar date read as UTC midnight is the day before.
vi.hoisted(() => {
  process.env.TZ = "America/New_York";
});

import {
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalUncheckableReason,
  FlagFactGlucose,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { CLINICIAN, VIEWER, makeGoal, makeProgress } from "./goal-fixtures.js";
import {
  acceptStepLine,
  setStepLine,
  changeLine,
  declinedLine,
  dueDate,
  endedLine,
  figureParts,
  goalRule,
  goalWindow,
  isJudged,
  measureName,
  measureValue,
  pinLabel,
  proposalLine,
  reachedLine,
  recordLine,
  standing,
  statusDetail,
  statusLine,
  termsLine,
  trajectoryWindow,
  uncheckableLine,
} from "./goal-phrases.svelte.js";

const mean = (over: Parameters<typeof makeGoal>[0] = {}) =>
  makeGoal({
    field: "mean",
    label: "Mean glucose",
    unit: "mg/dL",
    glucose: FlagFactGlucose.Level,
    range: undefined,
    color: undefined,
    scaleMax: 250,
    comparison: GoalComparison.AtMost,
    value: 154,
    ...over,
  });

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("the time zone these tests run in", () => {
  it("is west of UTC", () => {
    expect(new Date(2027, 2, 1).getTimezoneOffset()).toBeGreaterThan(0);
  });
});

describe("a goal's value in words", () => {
  it("writes a value at the places the API gives it", () => {
    expect(measureValue({ unit: "%", value: 4 }, 2.8)).toBe("2.8%");
    expect(measureValue({ unit: "%", value: 4 }, 4)).toBe("4%");
    expect(measureValue({ unit: "%", value: 60 }, 54.4)).toBe("54.4%");
    expect(figureParts({ unit: "%", value: 4 }, 2.8)).toEqual({ value: "2.8", unit: "%" });
    expect(figureParts({ unit: "%", value: 60 }, 54)).toEqual({ value: "54", unit: "%" });
  });

  it("never rounds a figure onto a goal it does not meet", () => {
    const goal = makeGoal({ value: 70, progress: makeProgress({ value: 69.6, distance: -0.4 }) });

    expect(figureParts(goal, 69.6)).toEqual({ value: "69.6", unit: "%" });
    expect(goalRule(goal)).toBe("At least 70%");
    expect(standing(goal)).toBe("0.4 points below the goal.");
    expect(pinLabel(goal)).toBe("69.6%. Goal: At least 70%. Not met.");
  });

  it("writes a glucose value as the app writes glucose: a whole mg/dL, or mmol/L to one place", () => {
    expect(measureValue({ unit: "mg/dL", glucose: FlagFactGlucose.Level, value: 154 }, 162)).toBe(
      "162 mg/dL"
    );
    expect(figureParts({ unit: "mg/dL", glucose: FlagFactGlucose.Level, value: 154 }, 162)).toEqual(
      { value: "162", unit: "mg/dL" }
    );
    glucoseUnits.current = "mmol";
    expect(measureValue({ unit: "mg/dL", glucose: FlagFactGlucose.Level, value: 154 }, 162)).toBe(
      "9.0 mmol/L"
    );
    expect(figureParts({ unit: "mg/dL", glucose: FlagFactGlucose.Level, value: 154 }, 162)).toEqual(
      { value: "9.0", unit: "mmol/L" }
    );
  });

  it("reads the server's glucose field, not the unit text, to know a value is glucose", () => {
    glucoseUnits.current = "mmol";
    expect(measureValue({ unit: "mg/dl", glucose: FlagFactGlucose.Level, value: 154 }, 162)).toBe(
      "9.0 mmol/L"
    );
    expect(measureValue({ unit: "mg/dL", glucose: FlagFactGlucose.None, value: 154 }, 162)).toBe(
      "162 mg/dL"
    );
  });

  it("reads a goal set at 8.5 mmol/L as 8.5 for a mmol/L reader and 153 for a mg/dL reader, in every place", () => {
    // 8.5 mmol/L is stored as 153.1547 mg/dL; the figure is the API's whole mg/dL.
    const goal = mean({
      value: 153.1547,
      progress: makeProgress({ value: 171, distance: 17.8453, change: -18 }),
    });
    const record = { kind: GoalEventKind.Set, subjectId: VIEWER, at: "2026-11-14T09:00:00Z" };

    expect(goalRule(goal)).toBe("At most 153 mg/dL");
    expect(recordLine(goal, record, VIEWER)).toBe("You set a goal: At most 153 mg/dL.");
    expect(pinLabel(goal)).toBe("171 mg/dL. Goal: At most 153 mg/dL. Not met.");
    expect(standing(goal)).toBe("18 mg/dL above the goal.");
    expect(proposalLine({ ...goal, state: GoalState.Proposed }, VIEWER)).toContain(
      "Goal: At most 153 mg/dL,"
    );

    glucoseUnits.current = "mmol";
    expect(goalRule(goal)).toBe("At most 8.5 mmol/L");
    expect(recordLine(goal, record, VIEWER)).toBe("You set a goal: At most 8.5 mmol/L.");
    expect(pinLabel(goal)).toBe("9.5 mmol/L. Goal: At most 8.5 mmol/L. Not met.");
    expect(figureParts(goal, 171)).toEqual({ value: "9.5", unit: "mmol/L" });
    expect(standing(goal)).toBe("1.0 mmol/L above the goal.");
    expect(changeLine(goal)).toBe("Down 1.0 mmol/L from the previous 14 days.");
    expect(proposalLine({ ...goal, state: GoalState.Proposed }, VIEWER)).toContain(
      "Goal: At most 8.5 mmol/L,"
    );
  });

  it("writes a glucose amount too small for the reader's places as less than the least they hold, never as zero", () => {
    const goal = mean({
      value: 153.1547,
      progress: makeProgress({ value: 154, distance: 0.8453, change: 0.3 }),
    });

    expect(standing(goal)).toBe("1 mg/dL above the goal.");
    expect(changeLine(goal)).toBe("Up less than 1 mg/dL from the previous 14 days.");
    glucoseUnits.current = "mmol";
    expect(standing(goal)).toBe("Less than 0.1 mmol/L above the goal.");
    expect(changeLine(goal)).toBe("Up less than 0.1 mmol/L from the previous 14 days.");
    expect(statusLine(goal)).toBe("Not met, less than 0.1 mmol/L above · Up less than 0.1 mmol/L");
  });

  it("writes any other unit after the number, and no unit for a fact without one", () => {
    expect(measureValue({ unit: "U", value: 40 }, 42.5)).toBe("42.5 U");
    expect(measureValue({ unit: undefined, value: 40 }, 42)).toBe("42");
    expect(figureParts({ unit: undefined, value: 40 }, 42)).toEqual({ value: "42", unit: "" });
  });
});

describe("a goal's due date", () => {
  it("is the calendar date the API gives, for a reader west of UTC too", () => {
    expect(dueDate("2027-03-01")).toBe("Mar 1, 2027");
    expect(dueDate("2027-01-01")).toBe("Jan 1, 2027");
    expect(dueDate("2027-03-01T00:00:00")).toBe("Mar 1, 2027");
  });

  it.each(["Pacific/Pago_Pago", "America/Los_Angeles", "Europe/Berlin", "Pacific/Kiritimati"])(
    "is the written day in %s",
    (zone) => {
      const original = process.env.TZ;
      process.env.TZ = zone;
      try {
        expect(dueDate("2027-03-01")).toBe("Mar 1, 2027");
        expect(dueDate("2027-01-01T00:00:00")).toBe("Jan 1, 2027");
      } finally {
        if (original === undefined) delete process.env.TZ;
        else process.env.TZ = original;
      }
    }
  );

  it("is the same date in the rule, the record and the pin's label", () => {
    const goal = makeGoal({ comparison: GoalComparison.AtMost, value: 4, dueOn: "2027-03-01" });

    expect(goalRule(goal)).toBe("At most 4% by Mar 1, 2027");
    expect(goalRule(makeGoal())).toBe("At least 60%");
    expect(
      recordLine(
        goal,
        { kind: GoalEventKind.Set, subjectId: VIEWER, at: "2026-11-14T09:00:00Z" },
        VIEWER
      )
    ).toBe("You set a goal: At most 4% by Mar 1, 2027.");
    expect(pinLabel({ ...goal, state: GoalState.Proposed })).toBe(
      "Goal: At most 4% by Mar 1, 2027. Proposed. Not in force."
    );
  });
});

describe("a goal's measure in words", () => {
  it("names the glucose the fact counts, in the reader's unit", () => {
    expect(measureName(makeGoal())).toBe("Time in consensus range, 70–180 mg/dL");
    glucoseUnits.current = "mmol";
    expect(measureName(makeGoal())).toBe("Time in consensus range, 3.9–10.0 mmol/L");
  });

  it("says that an own range that changes during the day is given by its widest limits", () => {
    const goal = makeGoal({
      label: "Time in own range",
      range: { low: 80, high: 160, variesOverDay: true },
    });
    expect(measureName(goal)).toBe("Time in own range, 80–160 mg/dL at the widest limits");
  });

  it.each([
    [{ high: 70, variesOverDay: false }, "Time in own range, under 70 mg/dL"],
    [{ high: 70, variesOverDay: true }, "Time in own range, under 70 mg/dL at the widest limits"],
    [{ low: 180, variesOverDay: false }, "Time in own range, over 180 mg/dL"],
    [{ low: 180, variesOverDay: true }, "Time in own range, over 180 mg/dL at the widest limits"],
  ])("names the one limit of an open range: %o", (range, name) => {
    expect(measureName(makeGoal({ label: "Time in own range", range }))).toBe(name);
  });

  it("is the label alone for a fact that counts no glucose range", () => {
    expect(measureName(makeGoal({ label: "CV", range: undefined }))).toBe("CV");
  });
});

describe("where a goal stands", () => {
  it("states the distance below or above the goal, in points for a percent", () => {
    expect(standing(makeGoal())).toBe("6 points below the goal.");
    expect(
      standing(
        makeGoal({
          comparison: GoalComparison.AtMost,
          value: 36,
          progress: makeProgress({ value: 37, distance: 1 }),
        })
      )
    ).toBe("1 point above the goal.");
  });

  it("states a distance under one point as the API gives it, never as zero", () => {
    const over = makeGoal({
      comparison: GoalComparison.AtMost,
      value: 4,
      progress: makeProgress({ value: 4.4, distance: 0.4 }),
    });
    expect(standing(over)).toBe("0.4 points above the goal.");
    expect(
      standing(makeGoal({ value: 70, progress: makeProgress({ value: 69.6, distance: -0.4 }) }))
    ).toBe("0.4 points below the goal.");
  });

  it("states a glucose distance and change in the reader's unit", () => {
    const far = mean({ progress: makeProgress({ value: 171, distance: 17, change: -18 }) });
    expect(standing(far)).toBe("17 mg/dL above the goal.");
    expect(changeLine(far)).toBe("Down 18 mg/dL from the previous 14 days.");
    glucoseUnits.current = "mmol";
    expect(standing(far)).toBe("0.9 mmol/L above the goal.");
    expect(changeLine(far)).toBe("Down 1.0 mmol/L from the previous 14 days.");
  });

  it("states a distance and change in any other unit, and with no unit", () => {
    const progress = makeProgress({ value: 50, distance: 8, change: 3 });
    expect(standing(makeGoal({ unit: "U", progress }))).toBe("8 U above the goal.");
    expect(changeLine(makeGoal({ unit: "U", progress }))).toBe("Up 3 U from the previous 14 days.");
    expect(standing(makeGoal({ unit: undefined, progress }))).toBe("8 above the goal.");
  });

  it("says met, and no more, for a goal that is met", () => {
    const progress = makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64, distance: 4 });
    expect(standing(makeGoal({ progress }))).toBe("Met.");
  });

  it("says not met for a figure with no distance", () => {
    expect(standing(makeGoal({ progress: makeProgress({ distance: undefined }) }))).toBe(
      "Not met."
    );
    expect(standing(makeGoal({ progress: makeProgress({ distance: 0 }) }))).toBe("Not met.");
  });

  it("states too little data with the coverage the API gives, and no data", () => {
    expect(
      standing(
        makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: 41.5 }) })
      )
    ).toBe("Too little data. The sensor data covers 41.5% of the last 14 days.");
    expect(
      standing(
        makeGoal({
          progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: undefined }),
        })
      )
    ).toBe("Too little data in the last 14 days.");
    expect(
      standing(
        makeGoal({ progress: makeProgress({ outcome: GoalOutcome.NoData, value: undefined }) })
      )
    ).toBe("No data in the last 14 days.");
  });

  it("says day, not days, for a goal over one day", () => {
    const oneDay = (over: Parameters<typeof makeProgress>[0]) =>
      makeGoal({ days: 1, progress: makeProgress(over) });

    expect(standing(oneDay({ outcome: GoalOutcome.NoData, value: undefined }))).toBe(
      "No data in the last 1 day."
    );
    expect(standing(oneDay({ outcome: GoalOutcome.TooLittleData, coverage: undefined }))).toBe(
      "Too little data in the last 1 day."
    );
    expect(standing(oneDay({ outcome: GoalOutcome.TooLittleData, coverage: 41 }))).toBe(
      "Too little data. The sensor data covers 41% of the last 1 day."
    );
    expect(
      standing(
        makeGoal({
          days: 2,
          progress: makeProgress({
            outcome: GoalOutcome.NoData,
            value: undefined,
          }),
        })
      )
    ).toBe("No data in the last 2 days.");
  });

  it("is empty for a goal with no progress or no figure", () => {
    expect(standing(makeGoal({ progress: undefined }))).toBe("");
    expect(changeLine(makeGoal({ progress: undefined }))).toBe("");
    expect(changeLine(makeGoal({ progress: makeProgress({ value: undefined }) }))).toBe("");
  });
});

describe("a goal the API says is overdue", () => {
  const overdue = { dueOn: "2027-03-01", overdue: true };

  it("says so first, with not met, for a goal that is not met", () => {
    expect(standing(makeGoal(overdue))).toBe("Due Mar 1, 2027. Not met. 6 points below the goal.");
    expect(
      standing(makeGoal({ ...overdue, progress: makeProgress({ distance: undefined }) }))
    ).toBe("Due Mar 1, 2027. Not met.");
  });

  it("says so first for a goal that is met, and for one with too little data or none", () => {
    const met = makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64, distance: 4 });
    expect(standing(makeGoal({ ...overdue, progress: met }))).toBe("Due Mar 1, 2027. Met.");
    expect(
      standing(
        makeGoal({
          ...overdue,
          progress: makeProgress({ outcome: GoalOutcome.NoData, value: undefined }),
        })
      )
    ).toBe("Due Mar 1, 2027. No data in the last 14 days.");
    expect(
      standing(
        makeGoal({
          ...overdue,
          progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: 41 }),
        })
      )
    ).toBe("Due Mar 1, 2027. Too little data. The sensor data covers 41% of the last 14 days.");
    expect(
      standing(
        makeGoal({
          ...overdue,
          progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: undefined }),
        })
      )
    ).toBe("Due Mar 1, 2027. Too little data in the last 14 days.");
  });

  it("says nothing of the due date for a goal the API does not say is overdue, whatever its date", () => {
    expect(standing(makeGoal({ dueOn: "2020-01-01", overdue: false }))).toBe(
      "6 points below the goal."
    );
    expect(standing(makeGoal({ dueOn: undefined, overdue: true }))).toBe(
      "6 points below the goal."
    );
  });
});

describe("a goal's change from the previous period", () => {
  it("states the change at the API's places, in points for a percent", () => {
    expect(changeLine(makeGoal())).toBe("Up 4 points from the previous 14 days.");
    expect(changeLine(makeGoal({ progress: makeProgress({ change: -0.1 }) }))).toBe(
      "Down 0.1 points from the previous 14 days."
    );
    expect(changeLine(makeGoal({ progress: makeProgress({ change: 1 }) }))).toBe(
      "Up 1 point from the previous 14 days."
    );
  });

  it("states no change for a change of zero", () => {
    expect(changeLine(makeGoal({ progress: makeProgress({ change: 0 }) }))).toBe(
      "No change from the previous 14 days."
    );
  });

  it("states that there is nothing to compare when the previous period had too little data or none", () => {
    for (const previousOutcome of [GoalOutcome.TooLittleData, GoalOutcome.NoData])
      expect(
        changeLine(makeGoal({ progress: makeProgress({ change: undefined, previousOutcome }) }))
      ).toBe("The previous 14 days had too little data to compare.");
  });

  it("says day, not days, for a goal over one day", () => {
    const oneDay = (over: Parameters<typeof makeProgress>[0]) =>
      makeGoal({ days: 1, progress: makeProgress(over) });

    expect(changeLine(oneDay({ change: 4 }))).toBe("Up 4 points from the previous 1 day.");
    expect(changeLine(oneDay({ change: -4 }))).toBe("Down 4 points from the previous 1 day.");
    expect(changeLine(oneDay({ change: 0 }))).toBe("No change from the previous 1 day.");
    expect(changeLine(oneDay({ change: undefined, previousOutcome: GoalOutcome.NoData }))).toBe(
      "The previous 1 day had too little data to compare."
    );
    expect(changeLine(makeGoal({ days: 2, progress: makeProgress({ change: 0 }) }))).toBe(
      "No change from the previous 2 days."
    );
  });

  it("is empty when the API gives no change", () => {
    expect(changeLine(makeGoal({ progress: makeProgress({ change: undefined }) }))).toBe("");
  });
});

describe("what the page states for a goal", () => {
  it("states when the goal was reached, and nothing when it was not", () => {
    expect(reachedLine({ reachedAt: "2026-11-12T15:00:00Z" })).toBe("Reached Nov 12, 2026.");
    expect(reachedLine({ reachedAt: undefined })).toBeNull();
  });

  it("states why a reader gets no progress", () => {
    expect(uncheckableLine({ uncheckable: GoalUncheckableReason.HistoryLimited })).toBe(
      "24 hours only. Progress over a period is not available."
    );
    expect(
      uncheckableLine({
        uncheckable: GoalUncheckableReason.MissingScope,
        missingScope: "glucose.read",
      })
    ).toBe('Your access does not include "View glucose readings". Progress is not available.');
    expect(
      uncheckableLine({
        uncheckable: GoalUncheckableReason.MissingScope,
        missingScope: "not.a.scope",
      })
    ).toBe("Your access does not include this data. Progress is not available.");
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
    expect(
      isJudged(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.Met, met: true }) }))
    ).toBe(true);
    expect(isJudged(makeGoal({ state: GoalState.Proposed }))).toBe(false);
    expect(
      isJudged(
        makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData, met: true }) })
      )
    ).toBe(false);
    expect(isJudged(makeGoal({ progress: undefined }))).toBe(false);
  });

  it("states the goal's rule in each line of the record, and names the reader as You and another member by name", () => {
    const at = "2026-11-14T09:00:00Z";
    const goal = makeGoal({ dueOn: "2027-03-01" });
    const rule = "At least 60% by Mar 1, 2027";
    const line = (entry: Parameters<typeof recordLine>[1]) => recordLine(goal, entry, VIEWER);

    expect(line({ kind: GoalEventKind.Agreed, subjectId: VIEWER, name: "Sam Reader", at })).toBe(
      `You agreed to a goal: ${rule}.`
    );
    expect(
      line({ kind: GoalEventKind.Proposed, subjectId: CLINICIAN, name: "Dr. Lena Ortiz", at })
    ).toBe(`Dr. Lena Ortiz proposed a goal: ${rule}.`);
    expect(
      recordLine(
        goal,
        { kind: GoalEventKind.Set, subjectId: VIEWER, name: "Sam Reader", at },
        undefined
      )
    ).toBe(`Sam Reader set a goal: ${rule}.`);
    expect(line({ kind: GoalEventKind.Declined, subjectId: VIEWER, at })).toBe(
      `You declined a goal: ${rule}.`
    );
    expect(line({ kind: GoalEventKind.Retired, at })).toBe(
      `A person whose account was deleted retired a goal: ${rule}.`
    );
    expect(line({ kind: GoalEventKind.Replaced, subjectId: VIEWER, at })).toBe(
      `You set a next step after a goal: ${rule}.`
    );
  });

  it("states a reached entry with the rule and no due date: the date is the entry's own", () => {
    const goal = makeGoal({ dueOn: "2027-03-01" });
    expect(
      recordLine(goal, { kind: GoalEventKind.Reached, at: "2026-11-14T09:00:00Z" }, VIEWER)
    ).toBe("Reached a goal: At least 60%.");
  });

  it("states a proposal: who proposed it, the goal, its days and when", () => {
    const proposal = makeGoal({
      state: GoalState.Proposed,
      comparison: GoalComparison.AtMost,
      value: 25,
      dueOn: "2027-04-01",
      label: "Time above consensus range",
      range: { low: 180, variesOverDay: false },
      proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
      record: [
        {
          kind: GoalEventKind.Proposed,
          subjectId: CLINICIAN,
          name: "Dr. Lena Ortiz",
          at: "2026-11-27T15:00:00Z",
        },
      ],
    });

    expect(proposalLine(proposal, VIEWER)).toBe(
      "Dr. Lena Ortiz proposed a goal for Time above consensus range, over 180 mg/dL. Goal: At most 25% by Apr 1, 2027, for the last 14 days. Proposed Nov 27, 2026."
    );
    expect(proposalLine(proposal, CLINICIAN)).toMatch(/^You proposed a goal for /);
  });

  it("states a proposal over one day as one day", () => {
    const proposal = makeGoal({
      days: 1,
      state: GoalState.Proposed,
      comparison: GoalComparison.AtMost,
      value: 25,
      dueOn: undefined,
      proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
      record: [
        {
          kind: GoalEventKind.Proposed,
          subjectId: CLINICIAN,
          name: "Dr. Lena Ortiz",
          at: "2026-11-27T15:00:00Z",
        },
      ],
    });

    expect(proposalLine(proposal, VIEWER)).toMatch(
      /, for the last 1 day\. Proposed Nov 27, 2026\.$/
    );
  });

  it("states a proposal that is a next step as one, with the terms of the goal it follows", () => {
    const step = makeGoal({
      id: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
      field: "cv",
      label: "CV",
      range: undefined,
      state: GoalState.Proposed,
      comparison: GoalComparison.AtMost,
      value: 33,
      previousGoalId: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
      proposedBy: { subjectId: CLINICIAN, name: "Dr. Lena Ortiz" },
      record: [
        {
          kind: GoalEventKind.Proposed,
          subjectId: CLINICIAN,
          name: "Dr. Lena Ortiz",
          at: "2026-11-27T15:00:00Z",
        },
      ],
      steps: [
        {
          goalId: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
          comparison: GoalComparison.AtMost,
          value: 36,
          state: GoalState.Active,
        },
        {
          goalId: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
          comparison: GoalComparison.AtMost,
          value: 33,
          state: GoalState.Proposed,
        },
      ],
    });

    expect(proposalLine(step, VIEWER)).toBe(
      "Dr. Lena Ortiz proposed the next step of the goal for CV (At most 36%). Next step: At most 33%, for the last 14 days. Proposed Nov 27, 2026."
    );
    expect(acceptStepLine(step)).toBe(
      "The goal in force (At most 36%) moves to Past goals. Its record stays."
    );
    expect(setStepLine({ unit: "%", comparison: GoalComparison.AtMost, value: 36 })).toBe(
      acceptStepLine(step)
    );
  });

  it("states a next step without the terms of the goal it follows where the reader was not given that goal", () => {
    const step = makeGoal({
      label: "CV",
      range: undefined,
      state: GoalState.Proposed,
      comparison: GoalComparison.AtMost,
      value: 33,
      previousGoalId: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
      steps: [],
    });

    expect(proposalLine(step, CLINICIAN)).toMatch(
      /^You proposed the next step of the goal for CV\. Next step: At most 33%, /
    );
    expect(acceptStepLine(step)).toBe("The goal in force moves to Past goals. Its record stays.");
  });

  it("states a proposal from its record, or its own start, where the API names no proposer", () => {
    const at = "2026-11-27T15:00:00Z";
    const fromRecord = makeGoal({
      state: GoalState.Proposed,
      proposedBy: undefined,
      record: [{ kind: GoalEventKind.Proposed, subjectId: CLINICIAN, name: "Dr. Lena Ortiz", at }],
    });
    expect(proposalLine(fromRecord, VIEWER)).toMatch(
      /^Dr\. Lena Ortiz proposed a goal for .* Proposed Nov 27, 2026\.$/
    );

    const bare = makeGoal({
      state: GoalState.Proposed,
      proposedBy: undefined,
      record: [],
      createdAt: at,
    });
    expect(proposalLine(bare, VIEWER)).toMatch(
      /^A person whose account was deleted proposed a goal for .* Proposed Nov 27, 2026\.$/
    );
  });

  it("states how a past goal ended", () => {
    const endedAt = "2026-11-14T15:00:00Z";
    expect(endedLine({ state: GoalState.Reached, endedAt })).toBe(
      "Reached and replaced Nov 14, 2026."
    );
    expect(endedLine({ state: GoalState.Retired, endedAt })).toBe("Retired Nov 14, 2026.");
    expect(endedLine({ state: GoalState.Declined, endedAt })).toBe("Declined Nov 14, 2026.");
    expect(endedLine({ state: GoalState.Replaced, endedAt })).toBe("Replaced Nov 14, 2026.");
    expect(endedLine({ state: GoalState.Retired })).toBe("Retired.");
  });

  it("states who declined a proposal and when, or when alone where the record does not say who", () => {
    const at = "2026-07-01T15:00:00Z";
    const record = [{ kind: GoalEventKind.Declined, subjectId: VIEWER, name: "Sam Reader", at }];
    expect(declinedLine({ state: GoalState.Declined, endedAt: at, record }, VIEWER)).toBe(
      "You declined it Jul 1, 2026."
    );
    expect(declinedLine({ state: GoalState.Declined, endedAt: at, record }, CLINICIAN)).toBe(
      "Sam Reader declined it Jul 1, 2026."
    );
    expect(declinedLine({ state: GoalState.Declined, endedAt: at, record: [] }, VIEWER)).toBe(
      "Declined Jul 1, 2026."
    );
  });

  it("says the bar and its pin for a screen reader, with a judgement only where the page states one", () => {
    expect(pinLabel(makeGoal())).toBe("54%. Goal: At least 60%. Not met.");
    expect(
      pinLabel(
        makeGoal({ progress: makeProgress({ outcome: GoalOutcome.Met, met: true, value: 64 }) })
      )
    ).toBe("64%. Goal: At least 60%. Met.");
    expect(
      pinLabel(makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData }) }))
    ).toBe("54%. Goal: At least 60%.");
    expect(pinLabel(makeGoal({ progress: undefined }))).toBe("Goal: At least 60%.");
  });
});

describe("a goal in a few words", () => {
  it("names the window as the last 24 hours for one day, and in days for more", () => {
    expect(goalWindow(1)).toBe("last 24 hours");
    expect(goalWindow(2)).toBe("last 2 days");
    expect(goalWindow(14)).toBe("last 14 days");
    expect(trajectoryWindow(1)).toBe("Last 24 hours, each week");
    expect(trajectoryWindow(30)).toBe("Last 30 days, each week");
  });

  it("puts the rule, the window and the due date on one line", () => {
    expect(termsLine(makeGoal())).toBe("At least 60%, last 14 days");
    expect(termsLine(makeGoal({ dueOn: "2027-03-01" }))).toBe(
      "At least 60%, last 14 days, by Mar 1, 2027"
    );
    expect(termsLine(mean({ days: 1 }))).toBe("At most 154 mg/dL, last 24 hours");
  });

  it("states where the goal stands and its change, apart by a dot", () => {
    expect(statusLine(makeGoal())).toBe("Not met, 6 points below · Up 4 points");
    const met = makeProgress({
      outcome: GoalOutcome.Met,
      met: true,
      value: 64,
      distance: 4,
      change: -2,
    });
    expect(statusLine(makeGoal({ progress: met }))).toBe("Met · Down 2 points");
    expect(statusLine(makeGoal({ progress: makeProgress({ change: 0 }) }))).toBe(
      "Not met, 6 points below · No change"
    );
  });

  it("says overdue first for a goal the API says is overdue", () => {
    expect(statusLine(makeGoal({ dueOn: "2027-03-01", overdue: true }))).toBe(
      "Overdue · Not met, 6 points below · Up 4 points"
    );
  });

  it("states too little data with its coverage, and no data", () => {
    expect(
      statusLine(
        makeGoal({
          progress: makeProgress({
            outcome: GoalOutcome.TooLittleData,
            coverage: 41,
            change: undefined,
          }),
        })
      )
    ).toBe("Too little data, 41% covered");
    expect(
      statusLine(
        makeGoal({
          progress: makeProgress({
            outcome: GoalOutcome.NoData,
            value: undefined,
            change: undefined,
          }),
        })
      )
    ).toBe("No data");
  });

  it("states why a reader gets no progress in place of the status", () => {
    const limited = makeGoal({
      progress: undefined,
      uncheckable: GoalUncheckableReason.HistoryLimited,
    });
    expect(statusLine(limited)).toBe("24 hours only. Progress over a period is not available.");
    expect(statusDetail(limited)).toBe("24 hours only. Progress over a period is not available.");
  });

  it("keeps the whole sentences, with the period compared, for a screen reader", () => {
    expect(statusDetail(makeGoal())).toBe(
      "6 points below the goal. Up 4 points from the previous 14 days."
    );
  });
});
