import { describe, expect, it } from "vitest";
import { traceThresholds, traceYMax } from "./person-trace";

const reading = (mgdl: number) => ({ mills: 0, mgdl });

describe("traceYMax", () => {
  it("holds the highest reading with headroom, with no floor under it", () => {
    const ceiling = traceYMax(undefined, [reading(120), reading(210)]);

    expect(ceiling).toBeGreaterThan(210);
    expect(ceiling).toBeLessThan(250);
  });

  it("holds the urgent-high cut when every reading is below it", () => {
    expect(traceYMax(250, [reading(100)])).toBeGreaterThan(250);
  });

  it("is null with no readings and no urgent-high cut, so there is nothing to draw", () => {
    expect(traceYMax(undefined, [])).toBeNull();
  });

  it("is null with no readings, whatever the urgent-high cut", () => {
    expect(traceYMax(250, [])).toBeNull();
  });
});

describe("traceThresholds", () => {
  it("sends no ceiling for a trace with nothing to size it from", () => {
    expect(traceThresholds(undefined, []).glucoseYMax).toBeUndefined();
  });

  it("takes the cut-points from the overview", () => {
    expect(
      traceThresholds({ urgentLow: 54, low: 70, high: 180, urgentHigh: 250 }, [
        reading(100),
      ])
    ).toMatchObject({ veryLow: 54, low: 70, high: 180, veryHigh: 250 });
  });
});
