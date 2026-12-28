import { describe, expect, it } from "vitest";
import { AdjustmentKind } from "#lib/api/index.js";
import {
  adjustmentName,
  adjustmentUse,
  exerciseDefinition,
} from "./exercise-adjustment-labels.svelte";

describe("exerciseDefinition", () => {
  it("names the exercise records and the overrides named like exercise when the request applied no marks", () => {
    const sourcesOnly =
      "Exercise is the time of exercise records from connected apps and devices and overrides with an exercise word in the name.";
    expect(exerciseDefinition({ markedTemporaryTargets: 0, markedOverrides: 0 })).toBe(sourcesOnly);
    expect(exerciseDefinition({})).toBe(sourcesOnly);
  });

  it.each([
    [1, 0, "and 1 marked temporary target"],
    [0, 2, "and 2 marked overrides"],
    [3, 1, "3 marked temporary targets, and 1 marked override"],
  ])(
    "counts %d marked temporary targets and %d marked overrides, and leaves out a kind with none",
    (markedTemporaryTargets, markedOverrides, marks) => {
      expect(exerciseDefinition({ markedTemporaryTargets, markedOverrides })).toBe(
        `Exercise is the time of exercise records from connected apps and devices, overrides with an exercise word in the name, ${marks}.`
      );
    }
  );

  it("says how many overrides named like exercise are cleared", () => {
    expect(exerciseDefinition({ clearedOverrides: 2 })).toMatch(
      /\. 2 overrides with an exercise word in the name are cleared and do not count\.$/
    );
    expect(exerciseDefinition({ clearedOverrides: 0 })).not.toMatch(/cleared/);
  });
});

describe("adjustmentUse", () => {
  it("says how often and how long an adjustment ran", () => {
    expect(adjustmentUse({ uses: 3, durationMs: 4.5 * 3_600_000 })).toBe(
      "Used 3 times, 4h 30m in total"
    );
    expect(adjustmentUse({ uses: 1, durationMs: 45 * 60_000 })).toBe("Used 1 time, 45m in total");
  });

  it("says a preset that never ran is not used", () => {
    expect(adjustmentUse({ uses: 0, durationMs: 0 })).toBe("Not used");
  });
});

describe("adjustmentName", () => {
  it("uses the name, else the insulin percentage of an unnamed override", () => {
    expect(
      adjustmentName({ identity: { kind: AdjustmentKind.TemporaryTarget, name: "Activity" } })
    ).toBe("Activity");
    expect(
      adjustmentName({ identity: { kind: AdjustmentKind.Override }, insulinPercent: 70 })
    ).toBe("70% insulin");
  });
});
