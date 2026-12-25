import { createCanvas, loadImage, Path2D } from "@napi-rs/canvas";
import { renderCapturedChart, type CapturedChart } from "layerchart/server";
import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import { GlucoseChart } from "@nocturne/charts";
import { paddedAxisMax, transformChartData } from "@nocturne/charts/core";
import { paint, resolveChartTheme } from "@nocturne/charts/server";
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

describe("the still glucose chart's basal lane", () => {
  it("hatches a gap in its own colour, and draws no rate in it", async () => {
    if (!("Path2D" in globalThis)) Object.assign(globalThis, { Path2D });
    const theme = resolveChartTheme("light");
    const capture: Partial<CapturedChart> = {};
    void render(GlucoseChart, {
      props: {
        data: transformChartData({
          maxBasalRate: 1,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          basalSeries: [
            { timestamp: start, rate: 1, fillColor: "insulin-temp-basal" },
            { timestamp: start + HOUR / 2, origin: "Unknown", fillColor: "insulin-basal-unknown" },
          ],
        }),
        xDomain: { from: new Date(start), to: new Date(start + HOUR) },
        glucoseUnits: "mg/dl",
        labels: glucoseChartLabels(),
        format: { locale: "en-US", hour12: true },
        static: { theme, width: 600, height: 400, capture },
      },
    }).body;
    const png = renderCapturedChart(capture as CapturedChart, {
      width: 600,
      height: 400,
      background: "#ffffff",
      createCanvas: (w, h) => createCanvas(w, h),
    });
    const canvas = createCanvas(600, 400).getContext("2d");
    canvas.drawImage(await loadImage(png), 0, 0);
    /** The colours met along a row through the lane, well inside `[from, to)`. */
    const colours = (from: number, to: number) => {
      const { data } = canvas.getImageData(from, 75, to - from, 1);
      const seen = new Set<string>();
      for (let i = 0; i < data.length; i += 4)
        seen.add([...data.slice(i, i + 3)].map((v) => v.toString(16).padStart(2, "0")).join(""));
      return seen;
    };
    const rate = colours(60, 300);
    const gap = colours(330, 570);
    expect(rate.size).toBe(1);
    expect(gap).toContain("ffffff");
    expect(gap.size).toBeGreaterThan(1);
    expect(gap).not.toContain([...rate][0]);
  });

  it("draws an extended bolus in its own colour on the scheduled basal", async () => {
    if (!("Path2D" in globalThis)) Object.assign(globalThis, { Path2D });
    const theme = resolveChartTheme("light");
    const capture: Partial<CapturedChart> = {};
    void render(GlucoseChart, {
      props: {
        data: transformChartData({
          maxBasalRate: 2,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          basalSeries: [
            {
              timestamp: start,
              rate: 2,
              scheduledRate: 1,
              extendedBolusRate: 1,
              origin: "ExtendedBolus",
              fillColor: "insulin-extended-bolus",
            },
          ],
        }),
        xDomain: { from: new Date(start), to: new Date(start + HOUR) },
        glucoseUnits: "mg/dl",
        labels: glucoseChartLabels(),
        format: { locale: "en-US", hour12: true },
        static: { theme, width: 600, height: 400, capture },
      },
    }).body;
    const png = renderCapturedChart(capture as CapturedChart, {
      width: 600,
      height: 400,
      background: "#ffffff",
      createCanvas: (w, h) => createCanvas(w, h),
    });
    const canvas = createCanvas(600, 400).getContext("2d");
    canvas.drawImage(await loadImage(png), 0, 0);
    const { data } = canvas.getImageData(300, 0, 1, 120);
    const hex = (y: number) =>
      [...data.slice(y * 4, y * 4 + 3)].map((v) => v.toString(16).padStart(2, "0")).join("");
    const column = Array.from({ length: 120 }, (_, y) => hex(y));
    const bolus = paint(theme, "var(--insulin-extended-bolus)").toLowerCase().replace("#", "");

    const first = column.indexOf(bolus);
    expect(first).toBeGreaterThan(0);
    // The schedule hangs from the top of the lane, translucent over the white page.
    expect(column[first - 5]).not.toBe("ffffff");
    expect(column[first - 5]).not.toBe(bolus);
  });

  it("cuts a rate above the axis at the edge of the lane", () => {
    if (!("Path2D" in globalThis)) Object.assign(globalThis, { Path2D });
    const theme = resolveChartTheme("light");
    const drawn = (rate: number) => {
      const capture: Partial<CapturedChart> = {};
      void render(GlucoseChart, {
        props: {
          data: transformChartData({
            maxBasalRate: 1,
            maxIob: 0,
            minIob: 0,
            maxCob: 0,
            basalSeries: [{ timestamp: start, rate, fillColor: "insulin-temp-basal" }],
          }),
          xDomain: { from: new Date(start), to: new Date(start + HOUR) },
          glucoseUnits: "mg/dl",
          labels: glucoseChartLabels(),
          format: { locale: "en-US", hour12: true },
          static: { theme, width: 600, height: 400, capture },
        },
      }).body;
      return Buffer.from(
        renderCapturedChart(capture as CapturedChart, {
          width: 600,
          height: 400,
          background: "#ffffff",
          createCanvas: (w, h) => createCanvas(w, h),
        })
      );
    };
    const atTheEdge = drawn(paddedAxisMax(0, 1)!);

    expect(drawn(1080).equals(atTheEdge)).toBe(true);
    expect(drawn(0.5).equals(atTheEdge)).toBe(false);
  });
});
