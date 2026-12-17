import { describe, expect, it } from "vitest";
import { PredictionDisplayMode } from "../enums.js";
import type { PredictionCurves, PredictionData } from "../predictions.js";
import { transformChartData } from "../transform.js";
import { createStaticChartView } from "./chart-data-view.svelte.js";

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

const NO_CURVES: PredictionCurves = { main: [], iobOnly: [], uam: [], cob: [], zeroTemp: [] };
const forecast = (curves: Partial<PredictionCurves>): PredictionData => ({
  timestamp: new Date(at(60)),
  currentBg: null,
  delta: null,
  eventualBg: null,
  iob: null,
  cob: null,
  sensitivityRatio: null,
  intervalMinutes: 5,
  curves: { ...NO_CURVES, ...curves },
});

function view(
  series: Partial<Parameters<typeof transformChartData>[0]>,
  predictions: PredictionData | null = null
) {
  return createStaticChartView({
    data: transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, ...series }),
    range: window(0, 60),
    predictions,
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

describe("the forecast on the glucose axis", () => {
  const curves = {
    main: [{ timestamp: at(90), value: 300 }],
    iobOnly: [{ timestamp: at(90), value: 310 }],
    zeroTemp: [{ timestamp: at(90), value: 320 }],
    uam: [{ timestamp: at(90), value: 330 }],
    cob: [{ timestamp: at(90), value: 340 }],
  };
  const withForecast = view({ glucoseData: [reading(10, 120)] }, forecast(curves));
  const drawn = { show: true, enabled: true, displayMode: PredictionDisplayMode.Cone };

  it.each([
    [PredictionDisplayMode.Cone, 340],
    [PredictionDisplayMode.Lines, 340],
    [PredictionDisplayMode.Main, 300],
    [PredictionDisplayMode.Iob, 310],
    [PredictionDisplayMode.Zt, 320],
    [PredictionDisplayMode.Uam, 330],
    [PredictionDisplayMode.Cob, 340],
  ])("counts the curves %s draws", (displayMode, highest) => {
    expect(
      withForecast.glucoseAxisMaxOver(window(0, 120), { ...drawn, displayMode })
    ).toBeCloseTo(highest * 1.05);
  });

  it.each(["main", "iobOnly", "zeroTemp", "uam", "cob"] as const)(
    "counts a peak of the %s curve in the cone",
    (name) => {
      const peak = view({}, forecast({ ...curves, [name]: [{ timestamp: at(90), value: 390 }] }));

      expect(peak.glucoseAxisMaxOver(window(0, 120), drawn)).toBeCloseTo(390 * 1.05);
    }
  );

  it("leaves out a forecast the chart does not draw", () => {
    const all = window(0, 120);

    expect(withForecast.glucoseAxisMaxOver(all)).toBeCloseTo(FLOOR);
    expect(withForecast.glucoseAxisMaxOver(all, { ...drawn, show: false })).toBeCloseTo(FLOOR);
    expect(withForecast.glucoseAxisMaxOver(all, { ...drawn, enabled: false })).toBeCloseTo(FLOOR);
    expect(view({}).glucoseAxisMaxOver(all, drawn)).toBeCloseTo(FLOOR);
  });

  it("leaves out the part of a forecast past the window", () => {
    expect(withForecast.glucoseAxisMaxOver(window(0, 60), drawn)).toBeCloseTo(FLOOR);
  });
});
