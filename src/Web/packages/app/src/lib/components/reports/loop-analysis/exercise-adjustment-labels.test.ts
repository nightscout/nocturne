import { describe, expect, it } from "vitest";
import { AdjustmentKind } from "#lib/api/index.js";
import { adjustmentName, adjustmentUse, exerciseDefinition } from "./exercise-adjustment-labels.svelte";

describe("exerciseDefinition", () => {
  it("says only exercise entries count while nothing is marked", () => {
    expect(exerciseDefinition({ saved: false, adjustments: [] })).toBe("Exercise is the time of exercise entries only.");
    expect(exerciseDefinition({ saved: true, markedTemporaryTargets: 0, markedOverrides: 0, adjustments: [] })).toBe(
      "Exercise is the time of exercise entries only."
    );
  });

  it("counts the marked temporary targets and overrides, and leaves out a kind with none marked", () => {
    expect(exerciseDefinition({ saved: true, markedTemporaryTargets: 1, markedOverrides: 0, adjustments: [] })).toBe(
      "Exercise is the time of exercise entries and 1 marked temporary target."
    );
  });
});

describe("adjustmentUse", () => {
  it("says how often and how long an adjustment ran", () => {
    expect(adjustmentUse({ uses: 3, durationMs: 4.5 * 3_600_000 })).toBe("Used 3 times, 4h 30m in total");
    expect(adjustmentUse({ uses: 1, durationMs: 45 * 60_000 })).toBe("Used 1 time, 45m in total");
  });

  it("says a preset that never ran is not used", () => {
    expect(adjustmentUse({ uses: 0, durationMs: 0 })).toBe("Not used");
  });
});

describe("adjustmentName", () => {
  it("uses the name, else the insulin percentage of an unnamed override", () => {
    expect(adjustmentName({ identity: { kind: AdjustmentKind.TemporaryTarget, name: "Activity" } })).toBe("Activity");
    expect(adjustmentName({ identity: { kind: AdjustmentKind.Override }, insulinPercent: 70 })).toBe("70% insulin");
  });
});
