import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import catalogue from "../../../app/src/lib/components/reports/custom/workspace/catalogue.fixture.json";
import CategoryBars from "./CategoryBars.svelte";
import {
  formatReportFact,
  formatReportFigure,
  formatReportValue,
  formatReportValueWithUnit,
  glucoseUnitsOf,
  type ReportFact,
  type ReportField,
} from "./types.js";

const german = { locale: "de-DE", hour12: false };
const english = { locale: "en", hour12: false };
const field = (unit: string | null, glucoseScale = false): ReportField => ({
  name: "v",
  label: "V",
  kind: "number",
  unit,
  glucoseScale,
});

describe("report values with their units", () => {
  it("writes a percentage the way the locale does", () => {
    expect(formatReportValueWithUnit(7.5, field("%"), english)).toBe("7.5%");
    expect(formatReportValueWithUnit(7.5, field("%"), german)).toBe("7,5\u00a0%");
  });

  it("splits a percentage's sign from its number for a design that sets it small", () => {
    expect(formatReportFigure(7.5, field("%"), english)).toEqual({
      text: "7.5",
      unit: "%",
    });
    expect(formatReportFigure(7.5, field("%"), german)).toEqual({
      text: "7,5",
      unit: "%",
    });
    expect(formatReportFigure(null, field("%"), german)).toEqual({
      text: "–",
      unit: null,
    });
  });

  it("writes a glucose value to one place in mmol/L and none in mg/dL, with the locale's mark", () => {
    expect(formatReportValue(10, field("mmol/L", true), english)).toBe("10.0");
    expect(formatReportValue(10, field("mmol/L", true), german)).toBe("10,0");
    expect(formatReportValueWithUnit(10, field("mmol/L", true), german)).toBe("10,0 mmol/L");
    expect(formatReportValue(120.4, field("mg/dL", true), german)).toBe("120");
  });

  it("leaves other units after a number", () => {
    expect(formatReportValueWithUnit(2.5, field("U"), german)).toBe("2,5 U");
  });
});

describe("a single stacked category bar", () => {
  it("writes each part's value and percent sign in the locale", () => {
    const part = (name: string): ReportField => ({
      name,
      label: name,
      kind: "number",
      unit: "%",
    });
    const layer = {
      fields: [
        { name: "range", label: "Range", kind: "category" as const },
        part("low"),
        part("high"),
      ],
      rows: [{ range: "Day", low: 7.5, high: 92.5 }],
      bindings: {
        x: "range",
        y: ["low", "high"],
        stacked: true,
        orientation: "horizontal" as const,
      },
    };
    const body = render(CategoryBars, {
      props: { layer, format: german },
    }).body;
    expect(body).toContain("7,5\u00a0%");
    expect(body).toContain("92,5\u00a0%");
    expect(render(CategoryBars, { props: { layer, format: english } }).body).toContain("7.5%");
  });
});

describe("glucose fields as the API sends them", () => {
  const fields: { name: string; label: string; unit: string | null }[] = [];
  for (const dataset of catalogue.datasets) for (const field of dataset.fields) fields.push(field);
  const named = (name: string): ReportField => {
    const found = fields.find((candidate) => candidate.name === name && candidate.unit === "mg/dL");
    if (!found) throw new Error(`The fixture has no glucose field ${name}`);
    return {
      name: found.name,
      label: found.label,
      kind: "number",
      unit: "mmol/L",
      marker: undefined,
    };
  };

  it("writes a mean, which carries no glucoseScale flag, to one place like every other glucose field", () => {
    const mean = named("mean");
    expect(mean.glucoseScale).toBeUndefined();
    expect(formatReportValue(10, mean, german)).toBe("10,0");
    expect(formatReportValueWithUnit(10, mean, german)).toBe("10,0 mmol/L");
    expect(formatReportFigure(10, mean, english)).toEqual({
      text: "10.0",
      unit: "mmol/L",
    });
  });

  it("writes a BG check the same way", () => {
    expect(formatReportValue(7.8, named("bgCheck"), german)).toBe("7,8");
  });

  it("agrees with the comparison table, which decides by the row's unit", () => {
    expect(glucoseUnitsOf({ unit: "mmol/L" })).toBe("mmol");
    expect(glucoseUnitsOf({ unit: "mg/dL" })).toBe("mg/dl");
    expect(glucoseUnitsOf({ unit: "U" })).toBeUndefined();
    expect(glucoseUnitsOf({})).toBeUndefined();
  });
});

describe("facts as the API sends them", () => {
  const one = (value: string, number: number, unit: string | null, minPlaces = 0, maxPlaces = 1) =>
    ({
      label: "Mean",
      value,
      valueParts: [{ number, minPlaces, maxPlaces }],
      unit,
    }) satisfies ReportFact;

  // `ReportFactTests` holds the API to these shapes.
  it.each([
    [one("10.0", 10, "mmol/L", 1, 1)],
    [one("120", 120, "mg/dL", 0, 0)],
    [one("42.5", 42.5, "%")],
    [one("7.0", 7, "%", 1, 1)],
  ])("writes $value $unit as a tile of the same figure does", (fact) => {
    for (const format of [english, german]) {
      const [{ number }] = fact.valueParts;
      expect(formatReportFact(fact, format)).toEqual({
        ...formatReportFigure(number, field(fact.unit), format),
        note: null,
      });
    }
  });

  it("writes a glucose and a percent fact in the viewer's format", () => {
    expect(formatReportFact(one("10.0", 10, "mmol/L", 1, 1), german).text).toBe("10,0");
    expect(formatReportFact(one("42.5", 42.5, "%"), german)).toMatchObject({
      text: "42,5",
      unit: "%",
    });
  });

  it("keeps the places a figure of another unit needs", () => {
    expect(formatReportFact(one("0.50", 0.5, null, 2, 2), german).text).toBe("0,50");
    expect(formatReportFact(one("0.125", 0.125, "U/h", 0, 3), german).text).toBe("0,125");
    expect(formatReportFact(one("4025", 4025, "steps", 0, 0), german).text).toBe("4.025");
  });

  it("writes both ends of a range and every number of a note", () => {
    const fact: ReportFact = {
      label: "Mean",
      value: "8.5 to 10.0",
      valueParts: [
        { number: 8.5, minPlaces: 1, maxPlaces: 1 },
        { text: " to " },
        { number: 10, minPlaces: 1, maxPlaces: 1 },
      ],
      unit: "mmol/L",
      note: "+1.5 mmol/L, over 97.5% of the range",
      noteParts: [
        { number: 1.5, minPlaces: 0, maxPlaces: 1, signed: true },
        { text: " mmol/L, over " },
        { number: 97.5, minPlaces: 0, maxPlaces: 1, percent: true },
        { text: " of the range" },
      ],
    };
    expect(formatReportFact(fact, german)).toEqual({
      text: "8,5 to 10,0",
      unit: "mmol/L",
      note: "+1,5 mmol/L, over 97,5\u00a0% of the range",
    });
    expect(formatReportFact(fact, english)).toEqual({
      text: fact.value,
      unit: "mmol/L",
      note: fact.note,
    });
  });

  it("keeps the plus of a signed percentage", () => {
    const fact: ReportFact = {
      label: "Change",
      value: "+2.5",
      valueParts: [{ number: 2.5, minPlaces: 0, maxPlaces: 1, signed: true }],
      unit: "%",
    };
    expect(formatReportFact(fact, german)).toMatchObject({ text: "+2,5", unit: "%" });
  });

  it("keeps the places of a small glucose difference", () => {
    const fact = one("-0.3", -0.3, "mg/dL", 0, 2);
    expect(formatReportFact(fact, english)).toEqual({ text: "-0.3", unit: "mg/dL", note: null });
  });

  it("prints words as they come", () => {
    const fact = { label: "Sensor age", value: "3d 4h", unit: null, note: "now" };
    expect(formatReportFact(fact, german)).toEqual({ text: "3d 4h", unit: null, note: "now" });
  });
});
