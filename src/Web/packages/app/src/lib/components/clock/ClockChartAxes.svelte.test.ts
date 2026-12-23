import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { transformChartData } from "@nocturne/charts/core";
import { TrackerCategory, type ClockChartConfig } from "#lib/api/index.js";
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

function chartWindow(withTracker = false) {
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
    trackerMarkers: withTracker
      ? [
          {
            id: "cannula",
            time: at - 40 * MINUTE,
            category: TrackerCategory.Cannula,
            color: "muted-foreground",
          },
        ]
      : [],
  });
}

async function renderChart(chartConfig: ClockChartConfig, withTracker = false) {
  const source = {
    data: null,
    chart: chartWindow(withTracker),
    predictions: null,
    chartError: null,
  };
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
    await renderChart({ asBackground: true });

    await plotted();
    expect(labelTexts()).toEqual([]);
  });

  it("prints the glucose axis, the time axis and the track names when it has its own row", async () => {
    await renderChart({ asBackground: false });

    await plotted();
    const texts = labelTexts();
    expect(texts).toContain("100");
    expect(timeAxisTexts().length).toBeGreaterThan(0);
    const names = texts.join(" ").toLowerCase();
    expect(names).toContain("basal");
    expect(names).toContain("iob");
  });

  describe("tracker expiry marker", () => {
    const withTrackers = { showTrackers: true };

    async function markDrawn() {
      await expect.poll(() => document.querySelector(`${BOX} svg rect[rx="8"]`)).not.toBeNull();
    }

    function clockTimes(): string[] {
      return labelTexts().filter((t) => /\d{1,2}:\d{2}/.test(t));
    }

    it("draws the tracker mark but prints no expiry time when it is the background", async () => {
      await renderChart({ ...withTrackers, asBackground: true }, true);

      await plotted();
      await markDrawn();
      expect(clockTimes()).toEqual([]);
    });

    it("prints the expiry time beside the tracker mark when it has its own row", async () => {
      await renderChart({ ...withTrackers, asBackground: false }, true);

      await plotted();
      await markDrawn();
      await expect.poll(() => clockTimes().length).toBeGreaterThan(0);
    });
  });
});
