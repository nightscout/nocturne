import { beforeEach, describe, expect, it, vi } from "vitest";
import { SensorRangeSide } from "@nocturne/api-client";

vi.mock("$app/env", () => ({ browser: false, dev: false }));
vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { applyPreferences } = await import("#lib/stores/appearance-store.svelte.js");
const { glucoseFigure, glucoseSpan, percentText } = await import("./day-figures");

const day = {
  count: 288,
  mean: 126,
  median: 120,
  min: 54,
  max: 250,
  standardDeviation: 36,
};
const noReadings = {
  count: 0,
  mean: 0,
  median: 0,
  min: 0,
  max: 0,
  standardDeviation: 0,
};

describe("day in review figures", () => {
  beforeEach(() => applyPreferences({ glucoseUnits: "mg/dl", regionFormat: "" }));

  it("says HIGH for a median that is past the range of the sensor, and for no other figure", () => {
    const high = {
      ...day,
      median: 401,
      percentiles: { outsideSensorRange: { p50: SensorRangeSide.Above } },
    };
    expect(glucoseFigure(high, "median")).toBe("HIGH");
    expect(glucoseFigure(high, "mean")).toBe("126 mg/dL");
  });

  it("writes the day's figures in the viewer's unit", () => {
    expect(glucoseFigure(day, "mean")).toBe("126 mg/dL");
    expect(glucoseFigure(day, "standardDeviation")).toBe("36 mg/dL");
    expect(glucoseSpan(day)).toBe("54–250 mg/dL");
    applyPreferences({ glucoseUnits: "mmol" });
    expect(glucoseSpan(day)).toBe("3.0–13.9 mmol/L");
  });

  it("writes LOW or HIGH for an end of the range past the sensor's, with a unit beside a number only", () => {
    const low = { ...day, min: 39, minOutsideSensorRange: SensorRangeSide.Below };
    const high = { max: 401, maxOutsideSensorRange: SensorRangeSide.Above };
    expect(glucoseSpan(low)).toBe("LOW–250 mg/dL");
    expect(glucoseSpan({ ...day, ...high })).toBe("54–HIGH mg/dL");
    expect(glucoseSpan({ ...low, ...high })).toBe("LOW–HIGH");
  });

  it("writes the range with the decimal mark of the regional format", () => {
    applyPreferences({ glucoseUnits: "mmol", regionFormat: "de-DE" });
    expect(glucoseSpan(day)).toBe("3,0–13,9 mmol/L");
  });

  it("writes a dash, not zero, for a day with no readings", () => {
    expect(glucoseFigure(noReadings, "mean")).toBe("–");
    expect(glucoseFigure(noReadings, "median")).toBe("–");
    expect(glucoseFigure(noReadings, "standardDeviation")).toBe("–");
    expect(glucoseSpan(noReadings)).toBe("–");
    expect(glucoseFigure(undefined, "mean")).toBe("–");
    expect(glucoseSpan(undefined)).toBe("–");
  });

  it("keeps a real zero when the day has readings", () => {
    expect(glucoseFigure({ ...day, standardDeviation: 0 }, "standardDeviation")).toBe("0 mg/dL");
  });

  it("writes a missing percent as a bare dash", () => {
    expect(percentText(undefined)).toBe("–");
    expect(percentText(null)).toBe("–");
    expect(percentText(32.46)).toBe("32.5%");
    expect(percentText(0)).toBe("0.0%");
  });
});
