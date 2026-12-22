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
});
