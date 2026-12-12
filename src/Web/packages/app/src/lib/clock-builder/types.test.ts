import { describe, expect, it } from "vitest";
import { TrackerCategory } from "#lib/api/index.js";
import { CHART_FEATURE_KEYS, TRACKER_CATEGORIES, isChartFeatureKey } from "./types";

describe("isChartFeatureKey", () => {
  it("knows every chart feature the web draws", () => {
    for (const key of CHART_FEATURE_KEYS) expect(isChartFeatureKey(key)).toBe(true);
  });

  it("refuses a switch that is not a feature, and an inherited name", () => {
    for (const key of ["showLegend", "hours", "toString", ""]) {
      expect(isChartFeatureKey(key), key).toBe(false);
    }
  });
});

describe("TRACKER_CATEGORIES", () => {
  it("offers every tracker category once", () => {
    expect([...TRACKER_CATEGORIES].sort()).toEqual(Object.values(TrackerCategory).sort());
  });
});
