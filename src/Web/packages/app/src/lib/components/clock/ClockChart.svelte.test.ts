import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";

type ShellProps = {
  engine: {
    nowMinute: number;
    displayDateRange: { from: Date };
    displayDateRangeWithPredictions: { to: Date };
    chartDataError: string | null;
  };
  legend: { bolus: boolean; carbs: boolean; iob: boolean };
  predictions: { show: boolean; displayMode: string; enabled: boolean };
  tracks?: (anchor: unknown) => void;
};

const shell = vi.hoisted(() => ({
  props: undefined as undefined | ShellProps,
  glucoseTrack: undefined as undefined | { lineColorMode: string; lineColor: string },
  predictionTracks: 0,
  doseTracks: 0,
}));

vi.mock("#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte", () => ({
  default: (anchor: unknown, props: ShellProps) => {
    shell.props = props;
    props.tracks?.(anchor);
  },
}));
vi.mock("@nocturne/charts", async (original) => ({
  ...(await original<object>()),
  BasalTrack: () => {},
  ThresholdRules: () => {},
  IobCobTrack: () => {
    shell.doseTracks++;
  },
  DeviceEventMarkers: () => {},
  TrackerMarkers: () => {},
  GlucoseTrack: (_anchor: unknown, props: { lineColorMode: string; lineColor: string }) => {
    shell.glucoseTrack = {
      get lineColorMode() {
        return props.lineColorMode;
      },
      get lineColor() {
        return props.lineColor;
      },
    };
  },
  PredictionTrack: () => {
    shell.predictionTracks++;
  },
}));

import type { ClockChartConfig } from "#lib/api/index.js";
import {
  chartLineColor,
  chartLineColorMode,
  predictionDisplayMode,
  predictionMinutes,
} from "#lib/stores/appearance-store.svelte.js";
import ClockChart from "./ClockChart.svelte";
import type { ClockDefaults } from "./clock-face-data.svelte";

const MINUTE = 60_000;

/** Values no web constant holds, so a draw that matches them read them from the served defaults. */
const served: ClockDefaults = {
  hours: 6,
  minutesAhead: 45,
  chart: {
    showIob: true,
    showCob: false,
    showBasal: false,
    showBolus: false,
    showCarbs: false,
    showDeviceEvents: false,
    showAlarms: false,
    showTrackers: false,
    showPredictions: true,
    lockToggles: true,
    showLegend: false,
    asBackground: false,
    predictionMinutes: 120,
    predictionDisplayMode: "lines",
    lineColorMode: "threshold",
    lineColor: "#abcdef",
  },
};

describe("ClockChart", () => {
  afterEach(() => {
    vi.useRealTimers();
    shell.props = undefined;
    shell.glucoseTrack = undefined;
    shell.predictionTracks = 0;
    shell.doseTracks = 0;
    predictionMinutes.current = 30;
    predictionDisplayMode.current = "cone";
    chartLineColorMode.current = "continuous";
    chartLineColor.current = "#22c55e";
  });

  async function renderChart() {
    return render(ClockChart, {
      props: {
        chartConfig: undefined,
        hours: undefined,
        glucoseUnits: "mg/dl",
        defaults: served,
      },
    });
  }

  async function renderWith(
    chartConfig: ClockChartConfig | undefined,
    predictions: object | null = {},
    read: { chart?: object | null; chartError?: string | null } = {}
  ) {
    const source = { data: null, chart: null, predictions, chartError: null, ...read };
    return render(ClockChart, {
      props: { chartConfig, hours: undefined, glucoseUnits: "mg/dl", defaults: served },
      context: new Map([["nocturne:app:clock-face-data", source]]),
    });
  }

  function lookbackHours(): number {
    return (
      (shell.props!.engine.nowMinute - shell.props!.engine.displayDateRange.from.getTime()) /
      (60 * MINUTE)
    );
  }

  function minutesAhead(): number {
    return (
      (shell.props!.engine.displayDateRangeWithPredictions.to.getTime() -
        shell.props!.engine.nowMinute) /
      MINUTE
    );
  }

  describe("chart settings", () => {
    it("draws the face's settings whatever the viewer has chosen", async () => {
      predictionMinutes.current = 240;
      predictionDisplayMode.current = "uam";
      chartLineColorMode.current = "threshold";
      chartLineColor.current = "#ff0000";

      await renderWith({
        showPredictions: true,
        predictionMinutes: 60,
        predictionDisplayMode: "lines",
        lineColorMode: "single",
        lineColor: "#112233",
      });

      expect(minutesAhead()).toBe(60);
      expect(shell.props!.predictions).toEqual({ show: true, displayMode: "lines", enabled: true });
      expect(shell.predictionTracks).toBe(1);
      expect(shell.glucoseTrack!.lineColorMode).toBe("single");
      expect(shell.glucoseTrack!.lineColor).toBe("#112233");
    });

    it("draws no predictions while the face has none to read", async () => {
      await renderWith({ showPredictions: true, predictionMinutes: 60 }, null);

      expect(minutesAhead()).toBeLessThan(60);
      expect(shell.props!.predictions.show).toBe(false);
    });

    it.each([
      ["names no chart config", undefined],
      ["names none of the settings", {}],
    ])("draws the served defaults for a face that %s", async (_name, chartConfig) => {
      predictionMinutes.current = 240;
      predictionDisplayMode.current = "uam";
      chartLineColorMode.current = "single";
      chartLineColor.current = "#ff0000";

      await renderWith(chartConfig);

      expect(shell.glucoseTrack!.lineColorMode).toBe("threshold");
      expect(shell.glucoseTrack!.lineColor).toBe("#abcdef");
      expect(minutesAhead()).toBe(120);
      expect(shell.props!.predictions.displayMode).toBe("lines");
      expect(lookbackHours()).toBe(6);
      expect(shell.props!.legend).toMatchObject({ bolus: false, carbs: false, iob: true });
    });

    it("draws the setting a face names over the served default", async () => {
      await renderWith({ showBolus: true, predictionMinutes: 15 }, {});

      expect(shell.props!.legend.bolus).toBe(true);
      expect(minutesAhead()).toBe(15);
    });

    it("draws the served default for a setting whose saved value names no known mode", async () => {
      await renderWith({ lineColorMode: "rainbow", predictionDisplayMode: "hologram" });

      expect(shell.glucoseTrack!.lineColorMode).toBe("threshold");
      expect(shell.props!.predictions.displayMode).toBe("lines");
    });
  });

  it.each([
    ["boluses alone draw one track of doses", { showBolus: true }, 1],
    ["carbs alone draw one track of doses", { showCarbs: true }, 1],
    ["no boluses, carbs, IOB or COB draw no track of doses", {}, 0],
  ])("%s", async (_name, on, tracks) => {
    await renderWith({
      showBolus: false,
      showCarbs: false,
      showIob: false,
      showCob: false,
      ...on,
    });

    expect(shell.doseTracks).toBe(tracks);
  });

  it("moves the window's end on to each new minute, checking every thirty seconds", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 10, 0, 40));
    await renderChart();
    const first = shell.props!.engine.nowMinute;
    expect(first).toBe(new Date(2026, 10, 30, 10, 0, 0).getTime());

    await vi.advanceTimersByTimeAsync(29_000);
    expect(shell.props!.engine.nowMinute).toBe(first);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(shell.props!.engine.nowMinute).toBe(first + MINUTE);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(shell.props!.engine.nowMinute).toBe(first + 2 * MINUTE);
  });

  it("holds no timer once it is gone", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const screen = await renderChart();
    expect(vi.getTimerCount()).toBe(1);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });

  describe("the error of a failed chart read", () => {
    it("is none, and no forecast is drawn, when the face holds no data source", async () => {
      await renderChart();

      expect(shell.props!.engine.chartDataError).toBeNull();
      expect(shell.props!.predictions.show).toBe(false);
    });

    it("is the source's when there is no chart to draw", async () => {
      await renderWith(undefined, null, { chartError: "The chart data could not be loaded." });

      expect(shell.props!.engine.chartDataError).toBe("The chart data could not be loaded.");
    });

    it("is none over a chart that is drawn", async () => {
      await renderWith(undefined, null, {
        chart: { glucoseData: [] },
        chartError: "The chart data could not be loaded.",
      });

      expect(shell.props!.engine.chartDataError).toBeNull();
    });
  });
});
