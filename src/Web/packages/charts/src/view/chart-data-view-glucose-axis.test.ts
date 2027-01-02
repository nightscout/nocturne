import { describe, expect, it } from "vitest";
import { transformChartData } from "../transform.js";
import {
  createChartDataView,
  createStaticChartView,
  type ChartDataViewSource,
} from "./chart-data-view.svelte.js";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => FROM + minutes * MINUTE;
const window = (from: number, to: number) => ({ from: new Date(at(from)), to: new Date(at(to)) });
const reading = (minutes: number, sgv: number) => ({
  time: at(minutes),
  sgv,
  direction: "Flat",
  dataSource: "dexcom",
});

const FLOOR = 250 * 1.05;

function view(series: Partial<Parameters<typeof transformChartData>[0]>) {
  return createStaticChartView({
    data: transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, ...series }),
    range: window(0, 60),
  });
}

describe("the glucose axis of a view", () => {
  const readings = view({
    glucoseData: [reading(10, 120), reading(30, 380)],
    invalidGlucoseData: [reading(20, 450)],
  });
  const over = (from: number, to: number) => readings.glucoseAxisMaxOver(window(from, to));

  it("pads the highest reading in the window, invalid readings included", () => {
    expect(over(0, 60)).toBeCloseTo(450 * 1.05);
  });

  it("follows the window it is asked for, down past a peak and back", () => {
    expect(over(25, 60)).toBeCloseTo(380 * 1.05);
    expect(over(0, 15)).toBeCloseTo(FLOOR);
    expect(over(0, 60)).toBeCloseTo(450 * 1.05);
  });

  it("counts a reading on either edge of the window", () => {
    expect(over(30, 60)).toBeCloseTo(380 * 1.05);
    expect(over(0, 30)).toBeCloseTo(450 * 1.05);
    expect(over(25, 30)).toBeCloseTo(380 * 1.05);
  });

  it("has room for an unsmoothed value above the line, inside the window only", () => {
    const smoothed = view({ glucoseData: [{ ...reading(20, 120), unsmoothedBehindMgdl: 420 }] });

    expect(smoothed.glucoseAxisMaxOver(window(0, 60))).toBeCloseTo(420 * 1.05);
    expect(smoothed.glucoseAxisMaxOver(window(30, 60))).toBeCloseTo(FLOOR);
  });

  it("counts a finger stick on either edge of the window", () => {
    const check = view({ bgCheckMarkers: [{ time: at(20), glucose: 420 }] });

    expect(check.glucoseAxisMaxOver(window(20, 60))).toBeCloseTo(420 * 1.05);
    expect(check.glucoseAxisMaxOver(window(0, 20))).toBeCloseTo(420 * 1.05);
  });

  it("is the floor when the window holds nothing on the glucose scale", () => {
    expect(over(40, 60)).toBeCloseTo(FLOOR);
    expect(view({}).glucoseAxisMaxOver(window(0, 60))).toBeCloseTo(FLOOR);
  });

  it("counts a finger stick in the window, with readings or without", () => {
    const check = { bgCheckMarkers: [{ time: at(20), glucose: 420 }] };

    expect(view(check).glucoseAxisMaxOver(window(0, 60))).toBeCloseTo(420 * 1.05);
    expect(view(check).glucoseAxisMaxOver(window(30, 60))).toBeCloseTo(FLOOR);
    expect(
      view({ ...check, glucoseData: [reading(10, 120)] }).glucoseAxisMaxOver(window(0, 60))
    ).toBeCloseTo(420 * 1.05);
  });
});

describe("the glucose line at the edge of the window", () => {
  const over = (glucoseData: ReturnType<typeof reading>[], from: number, to: number) =>
    view({ glucoseData }).glucoseAxisMaxOver(window(from, to));

  it("counts the line coming down from a peak just outside the left edge", () => {
    expect(over([reading(-5, 400), reading(10, 250)], 0, 60)).toBeCloseTo(350 * 1.05);
  });

  it("counts the line going up to a peak just outside the right edge", () => {
    expect(over([reading(50, 250), reading(65, 400)], 0, 60)).toBeCloseTo(350 * 1.05);
  });

  it("counts both edges of a window between two readings", () => {
    expect(over([reading(0, 280), reading(60, 400)], 15, 45)).toBeCloseTo(370 * 1.05);
    expect(over([reading(0, 400), reading(60, 280)], 15, 45)).toBeCloseTo(370 * 1.05);
  });

  it("counts no line across a gap that breaks the run", () => {
    const afterGap = { ...reading(10, 260), startsRun: true };
    const peakAfterGap = { ...reading(65, 400), startsRun: true };

    expect(over([reading(-5, 400), afterGap], 0, 60)).toBeCloseTo(260 * 1.05);
    expect(over([reading(50, 260), peakAfterGap], 0, 60)).toBeCloseTo(260 * 1.05);
  });

  it("draws no line from an invalid reading or a finger stick, so counts none", () => {
    const outside = view({
      glucoseData: [reading(10, 260)],
      invalidGlucoseData: [reading(-5, 400)],
      bgCheckMarkers: [{ time: at(-5), glucose: 400 }],
    });

    expect(outside.glucoseAxisMaxOver(window(0, 60))).toBeCloseTo(260 * 1.05);
  });
});

describe("the forecast on the glucose axis", () => {
  const readings = view({ glucoseData: [reading(10, 120)] });
  const line = (...points: [minutes: number, sgv: number][]) =>
    points.map(([minutes, sgv]) => ({ time: new Date(at(minutes)), sgv }));

  it("counts each line it is given inside the window", () => {
    const lines = [line([70, 150], [90, 300]), line([70, 150], [90, 340])];

    expect(readings.glucoseAxisMaxOver(window(0, 120), lines)).toBeCloseTo(340 * 1.05);
    expect(readings.glucoseAxisMaxOver(window(0, 120))).toBeCloseTo(FLOOR);
  });

  it("counts a line up to the edge it crosses, and not the part past it", () => {
    expect(readings.glucoseAxisMaxOver(window(0, 80), [line([70, 300], [90, 400])])).toBeCloseTo(
      350 * 1.05
    );
    expect(readings.glucoseAxisMaxOver(window(0, 60), [line([70, 300], [90, 400])])).toBeCloseTo(
      FLOOR
    );
  });
});

describe("whether a view's data is loaded", () => {
  const source = (fields: Partial<ChartDataViewSource>) =>
    createChartDataView({
      serverChartData: null,
      glucoseData: [],
      chartDataError: null,
      ...fields,
    } as ChartDataViewSource);

  it("is false until the source has answered", () => {
    expect(source({}).dataLoaded).toBe(false);
    expect(source({ dataLoaded: false }).dataLoaded).toBe(false);
  });

  it("is true for a payload with no readings, an error, or readings alone", () => {
    expect(view({}).dataLoaded).toBe(true);
    expect(source({ chartDataError: "Not allowed." }).dataLoaded).toBe(true);
    expect(
      source({ glucoseData: view({ glucoseData: [reading(10, 120)] }).glucoseData }).dataLoaded
    ).toBe(true);
    expect(source({ dataLoaded: true }).dataLoaded).toBe(true);
  });
});
