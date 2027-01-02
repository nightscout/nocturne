import { describe, expect, it } from "vitest";
import { GLUCOSE_NEUTRAL_COLOR, transformChartData } from "@nocturne/charts/core";
import type { Entry } from "#lib/websocket/types.js";
import { mergeRealtimeGlucose } from "./merge-glucose";

const thresholds = { veryLow: 54, low: 70, high: 180, veryHigh: 250 };

const entries: Entry[] = [
  { _id: "a", type: "sgv", mills: 1_000, sgv: 60 },
  { _id: "b", type: "sgv", mills: 2_000, sgv: 120 },
  { _id: "c", type: "sgv", mills: 3_000, sgv: 300 },
  { _id: "d", type: "sgv", mills: 9_000, sgv: 100 },
];

describe("mergeRealtimeGlucose", () => {
  it("draws nothing before either the server series or thresholds are known", () => {
    expect(mergeRealtimeGlucose(null, entries, 0, 10_000)).toEqual([]);
  });

  it("draws the readings in the window alone, coloured by the given thresholds, when there is no server series", () => {
    const points = mergeRealtimeGlucose(null, entries, 1_000, 3_000, thresholds);

    expect(points.map((p) => [p.time.getTime(), p.sgv, p.color])).toEqual([
      [1_000, 60, "var(--glucose-low)"],
      [2_000, 120, "var(--glucose-in-range)"],
      [3_000, 300, "var(--glucose-very-high)"],
    ]);
  });

  it("draws the readings in one neutral colour while the given thresholds are not known", () => {
    const points = mergeRealtimeGlucose(null, entries, 1_000, 3_000, null);

    expect(points.map((p) => [p.sgv, p.color])).toEqual([
      [60, GLUCOSE_NEUTRAL_COLOR],
      [120, GLUCOSE_NEUTRAL_COLOR],
      [300, GLUCOSE_NEUTRAL_COLOR],
    ]);
  });

  it("carries the unsmoothed value of a live reading, and none where there is none", () => {
    const live: Entry[] = [
      { _id: "a", type: "sgv", mills: 1_000, sgv: 118, unsmoothedBehindMgdl: 125 },
      { _id: "b", type: "sgv", mills: 2_000, sgv: 120 },
    ];

    const points = mergeRealtimeGlucose(null, live, 0, 10_000, thresholds);

    expect(points.map((p) => [p.sgv, p.unsmoothed])).toEqual([
      [118, 125],
      [120, undefined],
    ]);
    expect("unsmoothed" in points[1]).toBe(false);
  });

  it("colours the readings it adds by the server's thresholds when none are given", () => {
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      thresholds: { ...thresholds, high: 100 },
    });

    const points = mergeRealtimeGlucose(chartData, entries, 2_000, 2_000);

    expect(points.map((p) => p.color)).toEqual(["var(--glucose-high)"]);
  });

  it("adds the live tail past the end of the server series and keeps the server's own points", () => {
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      thresholds,
      glucoseData: [
        { time: 1_000, sgv: 90, direction: "Flat" },
        { time: 2_000, sgv: 95, direction: "Flat" },
      ],
    } as Parameters<typeof transformChartData>[0]);
    const tail: Entry[] = [
      { _id: "x", type: "sgv", mills: 2_000, sgv: 999 },
      { _id: "y", type: "sgv", mills: 3_000, sgv: 300 },
    ];

    const points = mergeRealtimeGlucose(chartData, tail, 0, 10_000);

    expect(points.map((p) => [p.time.getTime(), p.sgv])).toEqual([
      [1_000, 90],
      [2_000, 95],
      [3_000, 300],
    ]);
  });

  it("starts a run at a live reading further from the one before it than the server's gap limit", () => {
    const minute = 60_000;
    const chartData = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      thresholds,
      glucoseGapLimitMinutes: 15,
      glucoseData: [{ time: 0, sgv: 90 }],
    } as Parameters<typeof transformChartData>[0]);
    const live: Entry[] = [
      { _id: "x", type: "sgv", mills: 15 * minute, sgv: 100 },
      { _id: "y", type: "sgv", mills: 31 * minute, sgv: 110 },
      { _id: "z", type: "sgv", mills: 36 * minute, sgv: 115 },
    ];

    const points = mergeRealtimeGlucose(chartData, live, 0, 60 * minute);

    expect(points.map((p) => [p.time.getTime() / minute, p.startsRun === true])).toEqual([
      [0, false],
      [15, false],
      [31, true],
      [36, false],
    ]);
  });

  describe("with a gap a missed read left", () => {
    const minute = 60_000;
    const at = (minutes: number): Entry => ({
      _id: `m-${minutes}`,
      type: "sgv",
      mills: minutes * minute,
      sgv: 100,
    });
    const runStarts = (minutes: number[], gap: { from: number; to: number } | null) =>
      mergeRealtimeGlucose(
        null,
        minutes.map(at),
        0,
        200 * minute,
        thresholds,
        gap && { fromMs: gap.from * minute, toMs: gap.to * minute }
      )
        .filter((p) => p.startsRun)
        .map((p) => p.time.getTime() / minute);

    it("starts a run at the first reading after it", () => {
      expect(runStarts([0, 5, 60, 65], { from: 5, to: 58 })).toEqual([60]);
    });

    it("draws the same readings as one run without it", () => {
      expect(runStarts([0, 5, 60, 65], null)).toEqual([]);
    });

    it("leaves a break in the data outside it as it is", () => {
      expect(runStarts([0, 40, 45, 90], { from: 45, to: 88 })).toEqual([90]);
      expect(runStarts([0, 5, 40, 80], { from: 0, to: 5 })).toEqual([]);
    });

    it("keeps the line through live readings that fill it", () => {
      expect(runStarts([0, 5, 10, 15, 20, 25], { from: 0, to: 20 })).toEqual([]);
    });

    it("keeps the line of a sensor that sends every 15 minutes, and breaks it at a hole", () => {
      expect(runStarts([0, 15, 30, 45], { from: 0, to: 50 })).toEqual([]);
      expect(runStarts([0, 15, 30, 45, 106, 121], { from: 0, to: 110 })).toEqual([106]);
    });

    it("keeps the line over two readings a 5-minute sensor missed, and breaks it over three", () => {
      expect(runStarts([0, 5, 10, 25, 30], { from: 0, to: 30 })).toEqual([]);
      expect(runStarts([0, 5, 10, 30, 35], { from: 0, to: 30 })).toEqual([30]);
    });

    it("breaks at a hole while the gap has no known end", () => {
      expect(runStarts([0, 5, 60, 65], { from: 5, to: Infinity })).toEqual([60]);
    });
  });

  describe("with live readings that have no value", () => {
    const minute = 60_000;
    const live = (values: Record<number, number>): Entry[] =>
      Object.entries(values).map(([at, sgv]) => ({
        _id: `r-${at}`,
        type: "sgv",
        mills: Number(at) * minute,
        sgv,
      }));
    const shown = (points: ReturnType<typeof mergeRealtimeGlucose>) =>
      points.map((p) => [p.time.getTime() / minute, p.sgv, p.startsRun === true]);
    const values = { 0: 100, 5: 100, 10: 0, 15: 0, 20: 0, 25: 100, 30: 100 };

    it("leaves them out and breaks the line where they were", () => {
      expect(shown(mergeRealtimeGlucose(null, live(values), 0, 60 * minute, thresholds))).toEqual([
        [0, 100, false],
        [5, 100, false],
        [25, 100, true],
        [30, 100, false],
      ]);
    });

    it("keeps the line over one of them", () => {
      const points = mergeRealtimeGlucose(
        null,
        live({ 0: 100, 5: 0, 10: 100, 15: 100 }),
        0,
        60 * minute,
        thresholds
      );

      expect(shown(points)).toEqual([
        [0, 100, false],
        [10, 100, false],
        [15, 100, false],
      ]);
    });

    it("does not put back those that the server's series leaves out", () => {
      const chartData = transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        thresholds,
        glucoseGapLimitMinutes: 15,
        glucoseData: [
          { time: 0, sgv: 100 },
          { time: 5 * minute, sgv: 100 },
          { time: 25 * minute, sgv: 100, startsRun: true },
        ],
      } as Parameters<typeof transformChartData>[0]);

      expect(shown(mergeRealtimeGlucose(chartData, live(values), 0, 60 * minute))).toEqual([
        [0, 100, false],
        [5, 100, false],
        [25, 100, true],
        [30, 100, false],
      ]);
    });
  });

  it("keeps the side of the sensor's range a live reading was past", () => {
    const live: Entry[] = [
      { _id: "h", type: "sgv", mills: 1_000, sgv: 401, outsideSensorRange: "Above" },
      { _id: "i", type: "sgv", mills: 2_000, sgv: 401 },
    ];

    const points = mergeRealtimeGlucose(null, live, 0, 10_000, thresholds);

    expect(points.map((p) => p.outsideSensorRange)).toEqual(["Above", undefined]);
  });
});
