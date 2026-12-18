import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import { GlucoseChart } from "@nocturne/charts";
import { transformChartData } from "@nocturne/charts/core";
import { resolveChartTheme } from "@nocturne/charts/server";
import { glucoseChartLabels } from "./chart-labels.svelte";

const start = Date.UTC(2026, 9, 29, 6);
const HOUR = 60 * 60 * 1000;

function glucoseAxis(series: Partial<Parameters<typeof transformChartData>[0]>) {
  const capture: { chartState?: { yScale: { domain(): number[] } } } = {};
  void render(GlucoseChart, {
    props: {
      data: transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, ...series }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      static: { theme: resolveChartTheme("light"), width: 600, height: 400, capture },
    },
  }).body;
  return capture.chartState?.yScale.domain();
}

describe("the still glucose chart's axis", () => {
  it("stands at the floor for a window with no readings", () => {
    const [bottom, top] = glucoseAxis({
      carbMarkers: [{ time: start + HOUR / 2, carbs: 40, treatmentId: "c1" }],
    })!;

    expect(bottom).toBe(0);
    expect(top).toBeCloseTo(250 * 1.05);
  });

  it("holds a reading above the floor", () => {
    const [, top] = glucoseAxis({ glucoseData: [{ time: start + HOUR / 2, sgv: 410 }] })!;

    expect(top).toBeCloseTo(410 * 1.05);
  });
});
