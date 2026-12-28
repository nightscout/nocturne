import { describe, expect, it } from "vitest";
import {
  LowAfterDoseCause,
  RecurringEventBreakdownKind,
  RecurringEventKind,
  RecurringEventMealSlot,
  RecurringEventNotCheckedReason,
  RecurringEventTimeOfDay,
  SensorRangeSide,
  type RecurringEventResult,
} from "#lib/api/index.js";
import {
  breakdownLines,
  comparedText,
  countAxisEnd,
  exerciseSessionsText,
  countText,
  countTick,
  eventName,
  howFound,
  notCheckedText,
  occurrenceFigures,
} from "./recurring-events-labels.svelte";
import { recurringEventsResponse } from "./recurring-events.test-fixtures";

const rules = recurringEventsResponse().rules;
const ADVICE = /consider|should|usually points|too (strong|weak)|start here|frequent/i;

describe("eventName and howFound", () => {
  it.each(Object.values(RecurringEventKind))("names %s and states its rule as a fact", (kind) => {
    expect(eventName(kind)).not.toBe("Event");
    const rule = howFound(kind, rules);
    expect(rule).not.toBe("");
    expect(rule).not.toMatch(ADVICE);
  });

  it("states the bolus window of a rise with no carbs logged from both sides of its start", () => {
    expect(howFound(RecurringEventKind.RiseWithoutCarbs, rules)).toContain(
      "the manual bolus from 60 minutes before the rise starts to 15 minutes after it"
    );
  });

  it("states the site day of a long high only when site days are shown", () => {
    expect(howFound(RecurringEventKind.LongHigh, rules)).toContain(
      "Day 1 of a site is the first 24 hours after the last site change."
    );
    expect(howFound(RecurringEventKind.LongHigh, rules, { siteDays: false })).not.toMatch(/site/i);
  });

  it("counts the automatic boluses of a rise before a low only up to the low", () => {
    expect(howFound(RecurringEventKind.LowAfterDose, rules)).toContain(
      "U or more of automatic boluses before the low starts."
    );
  });

  it("says the filters keep an exercise session from the check", () => {
    expect(howFound(RecurringEventKind.DropDuringExercise, rules)).toContain(
      "The filters can remove part of an exercise session, or part of the 1 hour after it. Then the report does not check that session."
    );
  });

  it("states each rule in sentences of 20 words or fewer", () => {
    for (const kind of Object.values(RecurringEventKind))
      for (const sentence of howFound(kind, rules).split(/(?<=\.)\s+/))
        expect(sentence.split(/\s+/).length, sentence).toBeLessThanOrEqual(20);
  });

  it("says a slow rise does not stop the early-morning time", () => {
    const rule = howFound(RecurringEventKind.EarlyMorningRise, rules);
    expect(rule).toContain("increases 45 mg/dL or more in 30 minutes");
    expect(rule).toContain("A slower rise does not stop the time.");
  });
});

describe("notCheckedText", () => {
  it.each(Object.values(RecurringEventNotCheckedReason))(
    "says why a rule was not checked for %s",
    (reason) => {
      expect(notCheckedText(reason)).not.toBe("");
    }
  );
});

describe("exerciseSessionsText", () => {
  it("counts the sessions the filters kept from the check, in the singular and the plural", () => {
    expect(
      exerciseSessionsText({ exerciseSessionsChecked: 13, exerciseSessionsNotChecked: 1 })
    ).toBe(
      "Of 14 exercise sessions, 1 is not checked because the filters remove part of its time."
    );
    expect(
      exerciseSessionsText({ exerciseSessionsChecked: 12, exerciseSessionsNotChecked: 2 })
    ).toBe(
      "Of 14 exercise sessions, 2 are not checked because the filters remove part of their time."
    );
  });

  it("says nothing when every session was checked", () => {
    expect(
      exerciseSessionsText({ exerciseSessionsChecked: 3, exerciseSessionsNotChecked: 0 })
    ).toBeNull();
    expect(exerciseSessionsText({})).toBeNull();
  });
});

describe("breakdownLines", () => {
  it("states the bolus window of the rises that had one", () => {
    const lines = breakdownLines(
      {
        kind: RecurringEventBreakdownKind.ManualBolusNearRise,
        of: 3,
        buckets: [{ count: 2, share: 0.667 }],
      },
      3,
      rules
    );

    expect(lines).toEqual([
      "2 of 3 had a manual bolus from 60 minutes before the rise started to 15 minutes after it.",
    ]);
  });

  it("counts the nights checked in the singular and the plural", () => {
    const line = (of: number) =>
      breakdownLines(
        {
          kind: RecurringEventBreakdownKind.MedianStart,
          of,
          buckets: [{ count: 1, share: 1, minuteOfDay: 240 }],
        },
        1,
        rules
      )[1];

    expect(line(1)).toBe("It occurred on 1 of 1 night checked.");
    expect(line(4)).toBe("It occurred on 1 of 4 nights checked.");
  });

  it("says for how many the IOB is known when that is not all of them", () => {
    const lines = breakdownLines(
      { kind: RecurringEventBreakdownKind.IobAbove, of: 2, buckets: [{ count: 1, share: 0.5 }] },
      3,
      rules
    );

    expect(lines).toEqual([
      "1 of 2 started with more than 2.00 U of insulin on board.",
      "Insulin on board is known for 2 of 3.",
    ]);
  });

  it("states each cause in the words the occurrence has for it", () => {
    for (const cause of Object.values(LowAfterDoseCause)) {
      const [figure] = occurrenceFigures({ cause });
      expect(
        breakdownLines(
          { kind: RecurringEventBreakdownKind.Cause, of: 3, buckets: [{ count: 2, cause }] },
          3,
          rules
        )
      ).toEqual([`2 of 3 came ${figure.replace("After", "after")}.`]);
    }
  });

  it.each(Object.values(RecurringEventTimeOfDay))("states the hours of the %s", (timeOfDay) => {
    const lines = breakdownLines(
      { kind: RecurringEventBreakdownKind.TimeOfDay, of: 3, buckets: [{ count: 2, timeOfDay }] },
      3,
      rules
    );
    expect(lines).toEqual([expect.stringMatching(/^2 of 3 occurred from .+ to .+\.$/)]);
  });

  it.each([
    [RecurringEventMealSlot.Breakfast, /^2 of 3 occurred at breakfast time, from .+ to .+\.$/],
    [RecurringEventMealSlot.Lunch, /^2 of 3 occurred at lunch time, from .+ to .+\.$/],
    [RecurringEventMealSlot.Dinner, /^2 of 3 occurred at dinner time, from .+ to .+\.$/],
    [RecurringEventMealSlot.Other, /^2 of 3 occurred outside meal times\.$/],
    [undefined, /^2 of 3 occurred outside meal times\.$/],
  ])("states the meal time %s", (mealSlot, sentence) => {
    const lines = breakdownLines(
      { kind: RecurringEventBreakdownKind.MealSlot, of: 3, buckets: [{ count: 2, mealSlot }] },
      3,
      rules
    );
    expect(lines).toEqual([expect.stringMatching(sentence)]);
  });

  it("shows nothing without a breakdown", () => {
    expect(breakdownLines(undefined, 0, rules)).toEqual([]);
  });
});

describe("occurrenceFigures", () => {
  const { Above, Below } = SensorRangeSide;
  it.each([
    [{ startGlucose: 110, peak: 200 }, "110 to 200 mg/dL"],
    [{ startGlucose: 110, peak: 401, peakOutsideSensorRange: Above }, "110 mg/dL to HIGH"],
    [{ startGlucose: 39, startOutsideSensorRange: Below, peak: 200 }, "LOW to 200 mg/dL"],
    [{ startGlucose: 401, startOutsideSensorRange: Above }, "Start HIGH"],
    [{ startGlucose: 180 }, "Start 180 mg/dL"],
    [{ peak: 401, peakOutsideSensorRange: Above }, "Peak HIGH"],
    [{ peak: 250 }, "Peak 250 mg/dL"],
    [{ nadir: 39, nadirOutsideSensorRange: Below }, "Lowest LOW"],
    [{ nadir: 60 }, "Lowest 60 mg/dL"],
    [{ mean: 260 }, "Mean 260 mg/dL"],
    [{ mean: 260, meanIsEstimate: true }, "Mean ≈260 mg/dL"],
  ])("states the glucose of %o as %s", (occurrence, text) => {
    expect(occurrenceFigures(occurrence)).toEqual([text]);
  });

  it.each([
    [-30, "30 minutes before the rise started"],
    [-1, "1 minute before the rise started"],
    [0, "when the rise started"],
    [1, "1 minute after the rise started"],
    [10, "10 minutes after the rise started"],
  ])("states a bolus %d minutes from the rise as %s", (manualBolusMinutesFromRise, text) => {
    expect(occurrenceFigures({ manualBolusUnits: 2, manualBolusMinutesFromRise })).toEqual([
      `Manual bolus 2.00 U, ${text}`,
    ]);
  });

  it.each(Object.values(LowAfterDoseCause))("names the cause %s as a line of its own", (cause) => {
    expect(occurrenceFigures({ cause })).toEqual([expect.stringMatching(/^After /)]);
  });
});

describe("comparedText", () => {
  const result = (overrides: Partial<RecurringEventResult>): RecurringEventResult => ({
    count: 0,
    perWeek: 0,
    ...overrides,
  });

  it("states the compared range's count and rate, in the singular and the plural", () => {
    expect(comparedText(result({ count: 1, perWeek: 0.5 }))).toBe(
      "Compared range: 1 time, 0.50 each week."
    );
    expect(comparedText(result({ count: 4, perWeek: 2 }))).toBe(
      "Compared range: 4 times, 2.00 each week."
    );
    expect(comparedText(result({ count: 0, perWeek: 0 }))).toBe(
      "Compared range: 0 times, 0.00 each week."
    );
  });

  it("says that a range with no rate has none", () => {
    expect(comparedText(result({ count: 2, perWeek: undefined }))).toBe(
      "Compared range: 2 times, no rate for each week."
    );
  });

  it("says when the compared range did not check the rule or has no result for it", () => {
    expect(
      comparedText(result({ notCheckedReason: RecurringEventNotCheckedReason.NoGlucose }))
    ).toBe("Compared range: not checked.");
    expect(comparedText(null)).toBe("Compared range: no result.");
  });
});

describe("counts", () => {
  it("names one event and several", () => {
    expect(countText(1)).toBe("1 event");
    expect(countText(3)).toBe("3 events");
  });

  it("ends a count axis at whole numbers only, at 2 or more", () => {
    expect(countAxisEnd([{ byHour: [0, 1, 0] }, null])).toBe(2);
    expect(countAxisEnd([{ byHour: [0, 1] }, { byHour: [5] }])).toBe(5);
    expect(countTick(1)).toBe("1");
    expect(countTick(0.5)).toBe("");
  });
});
