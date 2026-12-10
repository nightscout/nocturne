import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";

type ShellProps = {
  engine: { nowMinute: number; displayDateRangeWithPredictions: { to: Date } };
  tracks?: (anchor: unknown) => void;
};

const shell = vi.hoisted(() => ({
  props: undefined as undefined | ShellProps,
  glucoseTrack: undefined as
    | undefined
    | { lineColorMode: string; lineColor: string },
  predictionTrack: undefined as undefined | { displayMode: string },
}));

vi.mock(
  "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte",
  () => ({
    default: (anchor: unknown, props: ShellProps) => {
      shell.props = props;
      props.tracks?.(anchor);
    },
  })
);
vi.mock("@nocturne/charts", async (original) => ({
  ...(await original<object>()),
  BasalTrack: () => {},
  ThresholdRules: () => {},
  IobCobTrack: () => {},
  DeviceEventMarkers: () => {},
  TrackerMarkers: () => {},
  GlucoseTrack: (
    _anchor: unknown,
    props: { lineColorMode: string; lineColor: string }
  ) => {
    shell.glucoseTrack = {
      get lineColorMode() {
        return props.lineColorMode;
      },
      get lineColor() {
        return props.lineColor;
      },
    };
  },
  PredictionTrack: (_anchor: unknown, props: { displayMode: string }) => {
    shell.predictionTrack = {
      get displayMode() {
        return props.displayMode;
      },
    };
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

const MINUTE = 60_000;

describe("ClockChart", () => {
  afterEach(() => {
    vi.useRealTimers();
    shell.props = undefined;
    shell.glucoseTrack = undefined;
    shell.predictionTrack = undefined;
    predictionMinutes.current = 30;
    predictionDisplayMode.current = "cone";
    chartLineColorMode.current = "continuous";
    chartLineColor.current = "#22c55e";
  });

  function renderChart() {
    return render(ClockChart, {
      props: {
        chartConfig: undefined,
        hours: undefined,
        glucoseUnits: "mg/dl",
      },
    });
  }

  function renderWith(
    chartConfig: ClockChartConfig | undefined,
    predictions: object | null = {}
  ) {
    const source = { data: null, chart: null, predictions };
    return render(ClockChart, {
      props: { chartConfig, hours: undefined, glucoseUnits: "mg/dl" },
      context: new Map([["nocturne:app:clock-face-data", source]]),
    });
  }

  function minutesAhead(): number {
    return (
      (shell.props!.engine.displayDateRangeWithPredictions.to.getTime() -
        shell.props!.engine.nowMinute) /
      MINUTE
    );
  }

  describe("chart settings", () => {
    it("draws the face's settings whatever the viewer has chosen", () => {
      predictionMinutes.current = 240;
      predictionDisplayMode.current = "uam";
      chartLineColorMode.current = "threshold";
      chartLineColor.current = "#ff0000";

      renderWith({
        showPredictions: true,
        predictionMinutes: 60,
        predictionDisplayMode: "lines",
        lineColorMode: "single",
        lineColor: "#112233",
      });

      expect(minutesAhead()).toBe(60);
      expect(shell.predictionTrack!.displayMode).toBe("lines");
      expect(shell.glucoseTrack!.lineColorMode).toBe("single");
      expect(shell.glucoseTrack!.lineColor).toBe("#112233");
    });

    it("draws no predictions while the face has none to read", () => {
      renderWith({ showPredictions: true, predictionMinutes: 60 }, null);

      expect(minutesAhead()).toBeLessThan(60);
      expect(shell.predictionTrack).toBeUndefined();
    });

    it.each([
      ["names no chart config", undefined],
      ["names none of the settings", { showPredictions: true }],
    ])("draws the app defaults for a face that %s", (_name, chartConfig) => {
      predictionMinutes.current = 240;
      predictionDisplayMode.current = "uam";
      chartLineColorMode.current = "single";
      chartLineColor.current = "#ff0000";

      renderWith(chartConfig === undefined ? undefined : { ...chartConfig });

      expect(shell.glucoseTrack!.lineColorMode).toBe("continuous");
      expect(shell.glucoseTrack!.lineColor).toBe("#22c55e");
      if (chartConfig !== undefined) {
        expect(minutesAhead()).toBe(30);
        expect(shell.predictionTrack!.displayMode).toBe("cone");
      }
    });
  });

  it("moves the window's end on to each new minute, checking every thirty seconds", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 10, 0, 40));
    renderChart();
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
    const screen = renderChart();
    expect(vi.getTimerCount()).toBe(1);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});
