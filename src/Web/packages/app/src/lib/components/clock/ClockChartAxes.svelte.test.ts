import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { transformChartData } from "@nocturne/charts/core";
import type { ClockChartConfig } from "#lib/api/index.js";
import Harness from "./ClockChartSizedHarness.test.svelte";
import type { ClockDefaults } from "./clock-face-data.svelte";

const MINUTE = 60_000;

const defaults: ClockDefaults = {
  hours: 3,
  minutesAhead: 30,
  chart: {
    showIob: true,
    showCob: false,
    showBasal: true,
    showBolus: false,
    showCarbs: false,
    showDeviceEvents: false,
    showAlarms: false,
    showTrackers: false,
    showPredictions: false,
    lockToggles: true,
    showLegend: false,
    asBackground: false,
    predictionMinutes: 30,
    predictionDisplayMode: "cone",
    lineColorMode: "continuous",
    lineColor: "#22c55e",
  },
};

function chartWindow() {
  const at = Math.floor(Date.now() / MINUTE) * MINUTE;
  const times = Array.from({ length: 24 }, (_, i) => at - (23 - i) * 5 * MINUTE);
  return transformChartData({
    maxBasalRate: 1,
    maxIob: 2,
    minIob: 0,
    maxCob: 0,
    glucoseData: times.map((time, i) => ({ time, sgv: 100 + i * 3 })),
    basalSeries: times.map((timestamp) => ({ timestamp, rate: 0.8, scheduledRate: 0.8 })),
    iobSeries: times.map((timestamp) => ({ timestamp, value: 1.2 })),
  });
}

function renderChart(chartConfig: ClockChartConfig) {
  const source = { data: null, chart: chartWindow(), predictions: null, chartError: null };
  return render(Harness, {
    props: { chartConfig, hours: undefined, glucoseUnits: "mg/dl", defaults },
    context: new Map([["nocturne:app:clock-face-data", source]]),
  });
}

async function plotted() {
  await expect
    .poll(() => document.querySelector('[data-testid="clock-chart-box"] path.stroke-2'))
    .not.toBeNull();
}

const BOX = '[data-testid="clock-chart-box"]';
const TIME_AXIS_ROOM = 30;

function textNodes(): SVGTextElement[] {
  return Array.from(document.querySelectorAll<SVGTextElement>(`${BOX} svg text`));
}

function labelTexts(): string[] {
  return textNodes().map((t) => t.textContent?.trim() ?? "");
}

/** The labels in the strip under the plot, where only the time axis prints. */
function timeAxisTexts(): string[] {
  const svg = document.querySelector(`${BOX} svg`)!;
  const floor = svg.getBoundingClientRect().bottom - TIME_AXIS_ROOM;
  return textNodes()
    .filter((t) => t.getBoundingClientRect().top >= floor)
    .map((t) => t.textContent?.trim() ?? "");
}

describe("ClockChart axis labels", () => {
  it("prints no axis, tick or track text when it is the background, and still draws the readings", async () => {
    renderChart({ asBackground: true });

    await plotted();
    expect(labelTexts()).toEqual([]);
  });

  it("prints the glucose axis, the time axis and the track names when it has its own row", async () => {
    renderChart({ asBackground: false });

    await plotted();
    const texts = labelTexts();
    expect(texts).toContain("100");
    expect(timeAxisTexts().length).toBeGreaterThan(0);
    const names = texts.join(" ").toLowerCase();
    expect(names).toContain("basal");
    expect(names).toContain("iob");
  });
});
