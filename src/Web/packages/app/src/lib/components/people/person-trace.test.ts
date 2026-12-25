import { describe, expect, it } from "vitest";
import { tracePoints, traceThresholds } from "./person-trace";

describe("tracePoints", () => {
  it("keeps the mark of a reading that readings are missing before", () => {
    const timestamp = new Date(1000).toISOString();
    expect(tracePoints([{ timestamp, mgdl: 90, startsRun: true }])).toEqual([
      { mills: 1000, mgdl: 90, startsRun: true },
    ]);
  });
});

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
