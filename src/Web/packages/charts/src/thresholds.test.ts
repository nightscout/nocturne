import { describe, it, expect } from "vitest";
import {
  FALLBACK_GLUCOSE_THRESHOLDS,
  glucoseAxisMax,
  glucoseAxisMaxOrFloor,
  highestGlucose,
  resolveChartThresholds,
} from "./thresholds";
import { getGlucoseColor } from "./colors";
import { transformChartData } from "./transform";

describe("FALLBACK_GLUCOSE_THRESHOLDS", () => {
  it("matches the boundaries the time-in-range reports use", () => {
    expect(FALLBACK_GLUCOSE_THRESHOLDS).toEqual({
      veryLow: 54,
      low: 70,
      high: 180,
      veryHigh: 250,
    });
  });

  it("does not colour hypoglycaemia as in-range", () => {
    // 55-69 mg/dL is hypoglycaemia; a `low` of 55 painted this band green.
    for (const mgdl of [55, 60, 65, 69]) {
      expect(getGlucoseColor(mgdl, FALLBACK_GLUCOSE_THRESHOLDS)).toBe("var(--glucose-low)");
    }
    expect(getGlucoseColor(70, FALLBACK_GLUCOSE_THRESHOLDS)).toBe("var(--glucose-in-range)");
  });
});

const FALLBACK_CHART_THRESHOLDS = {
  ...FALLBACK_GLUCOSE_THRESHOLDS,
  targetLow: null,
  targetHigh: null,
};

describe("resolveChartThresholds", () => {
  it("prefers the supplied values", () => {
    expect(
      resolveChartThresholds({
        veryLow: 50,
        low: 80,
        high: 160,
        veryHigh: 240,
        targetLow: 90,
        targetHigh: 150,
      })
    ).toEqual({
      veryLow: 50,
      low: 80,
      high: 160,
      veryHigh: 240,
      targetLow: 90,
      targetHigh: 150,
    });
  });

  it("fills omitted values from the fallback", () => {
    expect(resolveChartThresholds({ high: 160 })).toEqual({
      ...FALLBACK_CHART_THRESHOLDS,
      high: 160,
    });
  });

  it("treats a supplied 0 cut-point as absent", () => {
    // The API sends 0 for a tenant with no profile yet.
    expect(resolveChartThresholds({ veryLow: 0, low: 0, high: 0, veryHigh: 0 })).toEqual(
      FALLBACK_CHART_THRESHOLDS
    );
  });

  it("keeps supplied 0 targets", () => {
    expect(resolveChartThresholds({ targetLow: 0, targetHigh: 0 })).toMatchObject({
      targetLow: 0,
      targetHigh: 0,
    });
  });

  it("falls back entirely when there is no set to read", () => {
    expect(resolveChartThresholds()).toEqual(FALLBACK_CHART_THRESHOLDS);
    expect(resolveChartThresholds({})).toEqual(FALLBACK_CHART_THRESHOLDS);
  });

  it("keeps thresholds that are not known apart from served ones with a cut missing", () => {
    expect(resolveChartThresholds(null)).toBeNull();
  });

  it("is what the dashboard chart carries", () => {
    const supplied = { high: 160, targetLow: 90 };
    expect(
      transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, thresholds: supplied })
        .thresholds
    ).toEqual(resolveChartThresholds(supplied));
  });
});

describe("glucoseAxisMax", () => {
  it("keeps the very-high cut as the floor, with headroom", () => {
    expect(glucoseAxisMax(120)).toBeCloseTo(250 * 1.05);
    expect(glucoseAxisMax(250)).toBeCloseTo(250 * 1.05);
  });

  it("rises above the floor for a reading above it", () => {
    expect(glucoseAxisMax(380)).toBeCloseTo(380 * 1.05);
    expect(glucoseAxisMax(500)).toBeCloseTo(500 * 1.05);
  });

  it("takes a person's own very-high cut as the floor", () => {
    expect(glucoseAxisMax(120, 300)).toBeCloseTo(300 * 1.05);
    expect(glucoseAxisMax(320, 300)).toBeCloseTo(320 * 1.05);
  });

  it("is null without readings", () => {
    expect(glucoseAxisMax(null)).toBeNull();
    expect(glucoseAxisMax(undefined)).toBeNull();
    expect(glucoseAxisMax(0)).toBeNull();
  });
});

describe("glucoseAxisMaxOrFloor", () => {
  it("is the padded very-high cut where there is nothing to size to", () => {
    expect(glucoseAxisMaxOrFloor(null)).toBeCloseTo(250 * 1.05);
  });

  it("is the axis over the highest value otherwise", () => {
    expect(glucoseAxisMaxOrFloor(120)).toBeCloseTo(250 * 1.05);
    expect(glucoseAxisMaxOrFloor(380)).toBeCloseTo(380 * 1.05);
  });
});

describe("highestGlucose", () => {
  it("is the highest value, skipping the absent", () => {
    expect(highestGlucose([90, null, 310, undefined, 140])).toBe(310);
  });

  it("is null for none", () => {
    expect(highestGlucose([])).toBeNull();
    expect(highestGlucose([null])).toBeNull();
  });
});
