import { describe, expect, it } from "vitest";
import {
  formatHourLabel,
  formatWeekdayDate,
  formatCarbDisplay,
  formatInsulinDisplay,
  glucoseEdges,
  glucoseText,
  glucoseTickText,
  typedPercent,
  wholePercent,
} from "./format.js";

describe("glucoseEdges", () => {
  it("keeps the fixed digit on both edges of a mmol/L range", () => {
    expect(glucoseEdges(54, 180, "mmol", "en-US")).toBe("3.0–10.0");
  });

  it("writes whole mg/dL edges", () => {
    expect(glucoseEdges(70, 180, "mg/dl", "en-US")).toBe("70–180");
  });

  it("writes the decimal mark of the locale", () => {
    expect(glucoseEdges(70, 180, "mmol", "de-DE")).toBe("3,9–10,0");
  });
});

describe("glucoseText", () => {
  it("keeps the one place of a mmol/L value that ends in zero", () => {
    expect(glucoseText(180, "mmol", "en-US")).toBe("10.0");
  });

  it("writes the decimal mark of the locale", () => {
    expect(glucoseText(180, "mmol", "de-DE")).toBe("10,0");
    expect(glucoseText(70, "mmol", "de-DE")).toBe("3,9");
  });

  it("writes mg/dL as a whole number", () => {
    expect(glucoseText(180, "mg/dl", "de-DE")).toBe("180");
  });
});

describe("glucoseTickText", () => {
  it("drops the zero of a whole mmol/L tick and keeps a fraction", () => {
    expect(glucoseTickText(180, "mmol", "en-US")).toBe("10");
    expect(glucoseTickText(70, "mmol", "de-DE")).toBe("3,9");
  });
});

describe("percent", () => {
  it("puts the sign where the locale does", () => {
    expect(wholePercent(42, "en-US")).toBe("42%");
    expect(wholePercent(42, "de-DE")).toBe("42\u00a0%");
  });

  it("keeps the places of the data", () => {
    expect(typedPercent(110, "en-US")).toBe("110%");
    expect(typedPercent(69.6, "de-DE")).toBe("69,6\u00a0%");
  });
});

describe("a time axis's labels", () => {
  it("are in the zone given", () => {
    const at = new Date("2026-03-14T20:15:00Z");
    const format = { locale: "en-US", hour12: true, timeZone: "Asia/Kathmandu" };

    expect(formatHourLabel(at, format)).toMatch(/^2\s?AM$/);
    expect(formatWeekdayDate(at, format)).toBe("Sun, Mar 15");
  });
});

describe("insulin and carb amounts", () => {
  it("writes 0 as an amount, not as unknown", () => {
    expect(formatInsulinDisplay(0)).toBe("0.00");
    expect(formatCarbDisplay(0)).toBe("0");
  });

  it("rounds grams to the nearest, not up", () => {
    expect(formatCarbDisplay(7.2)).toBe("7");
  });
});
