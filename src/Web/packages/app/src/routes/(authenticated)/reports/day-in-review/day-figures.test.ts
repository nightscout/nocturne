import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: false, dev: false }));
vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { applyPreferences } =
  await import("#lib/stores/appearance-store.svelte.js");
const { glucoseFigure, glucoseSpan, percentFigure } =
  await import("./day-figures");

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
  beforeEach(() =>
    applyPreferences({ glucoseUnits: "mg/dl", regionFormat: "" })
  );

  it("writes the day's figures in the viewer's unit", () => {
    expect(glucoseFigure(day, "mean")).toBe("126 mg/dL");
    expect(glucoseFigure(day, "standardDeviation")).toBe("36 mg/dL");
    expect(glucoseSpan(day)).toBe("54–250 mg/dL");
    applyPreferences({ glucoseUnits: "mmol" });
    expect(glucoseSpan(day)).toBe("3.0–13.9 mmol/L");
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
    expect(
      glucoseFigure({ ...day, standardDeviation: 0 }, "standardDeviation")
    ).toBe("0 mg/dL");
  });

  it("writes a missing percent as a bare dash", () => {
    expect(percentFigure(undefined)).toBe("–");
    expect(percentFigure(null)).toBe("–");
    expect(percentFigure(32.46)).toBe("32.5%");
    expect(percentFigure(0)).toBe("0.0%");
  });
});
