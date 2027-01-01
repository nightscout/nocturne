import type { ComponentProps } from "svelte";
import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import PlotSnapshot from "./PlotSnapshot.svelte";
import { transformChartData } from "@nocturne/charts/core";

type Props = ComponentProps<typeof PlotSnapshot>;

const now = Date.UTC(2026, 9, 26, 12, 0, 0);
const readings = Array.from({ length: 12 * 12 }, (_, i) => ({
  time: now - i * 5 * 60 * 1000,
  sgv: 100 + 50 * Math.sin(i / 10),
}));

const thresholds = { low: 70, high: 180, veryLow: 54, veryHigh: 250 };

const props = (style: Partial<Props["style"]> = {}, rest: Partial<Props> = {}): Props => ({
  chartData: transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: readings,
    thresholds,
  }),
  nowMs: now,
  lookbackHours: 12,
  forecastMinutes: 0,
  size: { width: 1118, height: 450 },
  compact: false,
  style: {
    lineColorMode: "continuous",
    lineColor: "#22c55e",
    pointColorMode: "continuous",
    pointColor: "#22c55e",
    showPoints: true,
    showUnsmoothed: true,
    areaMode: "off",
    areaOpacity: 0.5,
    units: "mg/dl",
    rangePalette: "theme",
    ...style,
  },
  ...rest,
});

const snapshot = (p: Props) => render(PlotSnapshot, { props: p }).body;
const circleXs = (html: string) =>
  [...html.matchAll(/<circle cx="([-\d.]+)"/g)].map((m) => Number(m[1]));

describe("PlotSnapshot", () => {
  it("draws the glucose line at the reported size, with a point per reading", () => {
    const html = snapshot(props());

    expect(html).toMatch(/<svg width="1118" height="450"/);
    expect(html).toMatch(
      /<path d="M[-\d.]+,[-\d.]+C[^"]*" stroke="url\(#[^)]+\)" class="lc-path stroke-2 fill-none"/
    );
    expect(circleXs(html)).toHaveLength(readings.length);
  });

  it("draws the readings in the window and the two either side of it", () => {
    const twoDays = Array.from({ length: 48 * 12 }, (_, i) => ({
      time: now - i * 5 * 60 * 1000,
      sgv: 120,
    }));
    const html = snapshot(
      props(
        {},
        {
          chartData: transformChartData({
            maxBasalRate: 0,
            maxIob: 0,
            minIob: 0,
            maxCob: 0,
            glucoseData: twoDays,
            thresholds,
          }),
        }
      )
    );

    // 12 h of 5-minute readings, both ends included, and two before the window's start.
    expect(circleXs(html)).toHaveLength(12 * 12 + 1 + 2);
    expect(circleXs(html).filter((x) => x < 0)).toHaveLength(2);
  });

  it("writes only attributes onto the chart's elements", () => {
    const html = snapshot(props());

    expect(html).toContain('style="position: relative;');
    expect(html).not.toContain("[object Object]");
  });

  it("strokes a single-colour line flat and leaves points out when they are off", () => {
    const html = snapshot(
      props({ lineColorMode: "single", lineColor: "#123456", showPoints: false })
    );

    expect(html).toContain('stroke="#123456"');
    expect(html).not.toContain("<linearGradient");
    expect(html).not.toContain("<circle");
  });

  it("draws a run too short for a line as points when they are off", () => {
    const minutesAgo = (minutes: number, startsRun = false) => ({
      time: now - minutes * 60 * 1000,
      sgv: 120,
      startsRun,
    });
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [
        minutesAgo(600),
        minutesAgo(500),
        minutesAgo(305, true),
        minutesAgo(300),
        minutesAgo(200, true),
        minutesAgo(100),
      ],
      thresholds,
    });

    const at = (lookbackHours: number) =>
      circleXs(snapshot(props({ showPoints: false }, { chartData, lookbackHours })));
    expect(at(24)).toHaveLength(2);
    expect(at(6)).toHaveLength(0);
  });

  it("draws the unsmoothed values as the viewer's setting says", () => {
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: readings.map((r) => ({ ...r, unsmoothedBehindMgdl: r.sgv + 9 })),
      thresholds,
    });
    const rings = (showUnsmoothed: boolean) =>
      (
        snapshot(props({ showUnsmoothed }, { chartData })).match(
          /a[\d.]+,[\d.]+ 0 1,0 [\d.]+,0/g
        ) ?? []
      ).length;

    expect(rings(true)).toBe(readings.length);
    expect(rings(false)).toBe(0);
  });

  it("labels the glucose axis in the viewer's units", () => {
    const labels = [
      ...snapshot(props({ units: "mmol" })).matchAll(/class="lc-text-tspan">([^<]*)</g),
    ].map((m) => m[1].trim());
    expect(labels.slice(0, 4)).toEqual(["0.0", "2.8", "5.5", "8.3"]);
  });

  it("sizes the axis to a finger stick above the readings, as the live chart does", () => {
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [{ time: now - 5 * 60 * 1000, sgv: 120 }],
      bgCheckMarkers: [{ time: now - 20 * 60 * 1000, glucose: 410 }],
    });
    const labels = [
      ...snapshot(props({}, { chartData })).matchAll(/class="lc-text-tspan">([^<]*)</g),
    ].map((m) => m[1].trim());

    expect(labels.filter((label) => /^\d+$/.test(label))).toEqual([
      "0",
      "100",
      "200",
      "300",
      "400",
    ]);
  });

  it("draws the continuous line in the range palette the request resolved", () => {
    expect(snapshot(props({ rangePalette: "theme" }))).toContain("oklch(");
    const distinct = snapshot(props({ rangePalette: "clarity" }));
    expect(distinct).not.toContain("oklch(");
    expect(distinct).toContain("--glucose-");
  });

  it("fills under the line for an area style", () => {
    expect(snapshot(props({ areaMode: "full" }))).toContain("lc-area");
  });

  it("leaves the forecast's room at the right of the window", () => {
    const latest = (html: string) => Math.max(...circleXs(html));

    expect(latest(snapshot(props({}, { forecastMinutes: 60 })))).toBeLessThan(
      latest(snapshot(props()))
    );
  });
});
