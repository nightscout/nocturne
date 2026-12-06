import { describe, expect, it } from "vitest";
import type { ChartLabels } from "./labels.js";
import type { GlucoseUnits } from "./format.js";
import { transformChartData } from "./transform.js";
import { bgCheckTooltipRow } from "./tooltip-rows.js";
import { createStaticChartView } from "./view/chart-data-view.svelte.js";
import { TREATMENT_PROXIMITY_MS } from "./view/proximity.js";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => new Date(FROM + minutes * MINUTE);

function chartWithCheck(glucoseUnits: GlucoseUnits, mgdl = 126) {
  const view = createStaticChartView({
    data: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      bgCheckMarkers: [{ time: at(30).getTime(), glucose: mgdl, glucoseType: "Finger" }],
    }),
    range: { from: at(0), to: at(60) },
  });
  return { view, glucoseUnits, labels: { fingerstickBg: "Fingerstick BG" } as ChartLabels };
}

describe("bgCheckTooltipRow", () => {
  it("writes the reading in the person's unit, as the glucose row does", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl"), at(31))).toMatchObject({
      label: "Fingerstick BG",
      value: "126 mg/dL",
    });
    expect(bgCheckTooltipRow(chartWithCheck("mmol", 140), at(31))?.value).toBe("7.8 mmol/L");
  });

  it("colours the row by the range the reading falls in", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl", 126), at(30))?.color).toBe("var(--glucose-in-range)");
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl", 300), at(30))?.color).toBe("var(--glucose-very-high)");
  });

  it("has no row when no check is near", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl"), at(55))).toBeUndefined();
  });

  it("takes the check nearest the time, the earlier one on a tie", () => {
    const view = createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        bgCheckMarkers: [
          { time: at(28).getTime(), glucose: 100 },
          { time: at(31).getTime(), glucose: 110 },
        ],
      }),
      range: { from: at(0), to: at(60) },
    });
    const chart = { view, glucoseUnits: "mg/dl" as const, labels: { fingerstickBg: "Fingerstick BG" } as ChartLabels };

    expect(bgCheckTooltipRow(chart, at(30))?.value).toBe("110 mg/dL");
    expect(bgCheckTooltipRow(chart, at(29.5))?.value).toBe("100 mg/dL");
  });

  it("reaches up to, but not including, the treatment proximity", () => {
    const chart = chartWithCheck("mg/dl");
    const check = at(30).getTime();
    expect(bgCheckTooltipRow(chart, new Date(check + TREATMENT_PROXIMITY_MS - 1))).toBeDefined();
    expect(bgCheckTooltipRow(chart, new Date(check + TREATMENT_PROXIMITY_MS))).toBeUndefined();
  });
});
