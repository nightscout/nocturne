import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import CategoryBars from "./CategoryBars.svelte";
import {
  formatReportFigure,
  formatReportValue,
  formatReportValueWithUnit,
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
    expect(formatReportValueWithUnit(7.5, field("%"), german)).toBe(
      "7,5\u00a0%",
    );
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
    expect(formatReportValueWithUnit(10, field("mmol/L", true), german)).toBe(
      "10,0 mmol/L",
    );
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
    expect(
      render(CategoryBars, { props: { layer, format: english } }).body,
    ).toContain("7.5%");
  });
});
