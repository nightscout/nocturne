import { describe, expect, it } from "vitest";
import { traceThresholds } from "./person-trace";

describe("traceThresholds", () => {
  it("takes the cut-points from the overview", () => {
    expect(traceThresholds({ urgentLow: 54, low: 70, high: 180, urgentHigh: 250 })).toEqual({
      veryLow: 54,
      low: 70,
      high: 180,
      veryHigh: 250,
    });
  });

  it("leaves every cut-point open for a person with none", () => {
    expect(traceThresholds(undefined)).toEqual({
      veryLow: undefined,
      low: undefined,
      high: undefined,
      veryHigh: undefined,
    });
  });
});
