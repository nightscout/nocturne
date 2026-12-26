import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: false, dev: false }));
vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { applyPreferences } = await import("#lib/stores/appearance-store.svelte.js");
const {
  a1cFigureUnit,
  a1cLabel,
  formatA1c,
  formatA1cFigure,
  formatA1cNumber,
  formatA1cZone,
  formatGmi,
} = await import("./a1c-formatting");

describe("A1c presentation", () => {
  beforeEach(() =>
    applyPreferences({
      a1cName: "HbA1c",
      a1cUnits: "percent",
      regionFormat: "",
    })
  );

  it("distinguishes measured and estimated values with either preferred name", () => {
    expect(a1cLabel()).toBe("HbA1c");
    expect(a1cLabel(true)).toBe("eHbA1c");
    applyPreferences({ a1cName: "A1c" });
    expect(a1cLabel()).toBe("A1c");
    expect(a1cLabel(true)).toBe("eA1c");
  });

  it("formats the backend supplied value for the selected unit without recalculating it", () => {
    const value = { percent: 7, mmolMol: 53 };
    expect(formatA1c(value)).toBe("7.00%");
    applyPreferences({ a1cUnits: "mmol/mol" });
    expect(formatA1c(value)).toBe("53.0 mmol/mol");
    expect(formatA1c(undefined)).toBe("–");
    expect(formatA1cNumber(NaN)).toBe("–");
  });

  it("shows one more significant digit than a lab report", () => {
    expect(formatA1c({ percent: 6.5432, mmolMol: 50.3071 })).toBe("6.54%");
    applyPreferences({ a1cUnits: "mmol/mol" });
    expect(formatA1c({ percent: 6.5432, mmolMol: 50.3071 })).toBe("50.3 mmol/mol");
  });

  it("writes the percent form in the viewer's regional format", () => {
    applyPreferences({ regionFormat: "de-DE" });
    expect(formatA1c({ percent: 7, mmolMol: 53 })).toBe("7,00\u00a0%");
    expect(formatA1cFigure({ percent: 7, mmolMol: 53 })).toEqual({ text: "7,00", sign: "%" });
    expect(formatGmi(6.84)).toBe("6,8\u00a0%");
    applyPreferences({ a1cUnits: "mmol/mol" });
    expect(formatA1cFigure({ percent: 7, mmolMol: 53 })).toBe("53.0");
    expect(a1cFigureUnit()).toBe("mmol/mol");
  });

  it("writes a zone's range with one percent form beside the A1c itself", () => {
    expect(formatA1cZone(5.7, 6.4, false)).toBe("5.70% – 6.40%");
    expect(formatA1cZone(6.5, 9, true)).toBe("> 6.50%");
    applyPreferences({ regionFormat: "de-DE" });
    expect(formatA1cZone(5.7, 6.4, false)).toBe("5,70–6,40\u00a0%");
    expect(formatA1cZone(6.5, 9, true)).toBe("> 6,50\u00a0%");
    expect(formatA1c({ percent: 6.54, mmolMol: 48 })).toBe("6,54\u00a0%");
    applyPreferences({ a1cUnits: "mmol/mol" });
    expect(formatA1cZone(39, 46, false)).toBe("39.0–46.0 mmol/mol");
    expect(formatA1cZone(48, 130, true)).toBe("> 48.0 mmol/mol");
  });

  it("writes a GMI to one place as a percent, whatever the A1c unit", () => {
    expect(formatGmi(6.84)).toBe("6.8%");
    expect(formatGmi(7)).toBe("7.0%");
    applyPreferences({ a1cUnits: "mmol/mol" });
    expect(formatGmi(6.84)).toBe("6.8%");
  });

  it("writes the decimal mark of the regional format", () => {
    applyPreferences({ regionFormat: "de-DE" });
    expect(formatGmi(7.06)).toBe("7,1\u00a0%");
  });

  it("writes a missing GMI as a dash", () => {
    expect(formatGmi(undefined)).toBe("–");
    expect(formatGmi(null)).toBe("–");
    expect(formatGmi(NaN)).toBe("–");
  });

  it("writes the API's zero for no data as a dash", () => {
    expect(formatGmi(0)).toBe("–");
    expect(formatGmi(-1)).toBe("–");
    expect(formatGmi(3.31)).toBe("3.3%");
  });
});
