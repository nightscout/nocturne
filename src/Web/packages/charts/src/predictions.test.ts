import { describe, expect, it } from "vitest";
import { PredictionDisplayMode } from "./enums.js";
import {
  drawnForecast,
  forecastCone,
  forecastFor,
  type PredictionCurves,
  type PredictionData,
} from "./predictions.js";

const MINUTE = 60_000;
const curve = (...values: number[]) =>
  values.map((value, i) => ({ timestamp: i * 5 * MINUTE, value }));
const at = (minutes: number) => new Date(minutes * MINUTE);

const curves: PredictionCurves = {
  main: curve(100, 110, 120),
  iobOnly: curve(100, 90, 80),
  zeroTemp: curve(100, 95, 90),
  uam: curve(100, 150, 200, 400),
  cob: curve(100, 140),
};

describe("forecastCone", () => {
  it("spans every curve at each point of the main one", () => {
    expect(forecastCone(curves)).toEqual([
      { time: at(0), min: 100, max: 100 },
      { time: at(5), min: 90, max: 150 },
      { time: at(10), min: 80, max: 200 },
    ]);
  });

  it("follows the first curve that has points", () => {
    const cone = forecastCone({ ...curves, main: [] });

    expect(cone.map((point) => point.max)).toEqual([100, 150, 200]);
  });

  it("is empty when no curve has points", () => {
    expect(forecastCone({ main: [], iobOnly: [], zeroTemp: [], uam: [], cob: [] })).toEqual([]);
  });

  it("ends at the time it is given, a point exactly at it included", () => {
    expect(forecastCone(curves, 5 * MINUTE).map((point) => point.time)).toEqual([at(0), at(5)]);
  });
});

describe("drawnForecast", () => {
  const heights = (mode: PredictionDisplayMode, until?: number) =>
    drawnForecast(curves, mode, until).map((line) => line.map((point) => point.sgv));

  it.each([
    [PredictionDisplayMode.Main, [[100, 110, 120]]],
    [PredictionDisplayMode.Iob, [[100, 90, 80]]],
    [PredictionDisplayMode.Zt, [[100, 95, 90]]],
    [PredictionDisplayMode.Uam, [[100, 150, 200, 400]]],
    [PredictionDisplayMode.Cob, [[100, 140]]],
    [
      PredictionDisplayMode.Lines,
      [
        [100, 110, 120],
        [100, 90, 80],
        [100, 95, 90],
        [100, 150, 200, 400],
        [100, 140],
      ],
    ],
    [PredictionDisplayMode.Cone, [[100, 150, 200]]],
  ])("gives the lines the %s mode draws", (mode, lines) => {
    expect(heights(mode)).toEqual(lines);
  });

  it("ends each line at the time it is given, a point exactly at it included", () => {
    expect(heights(PredictionDisplayMode.Uam, 10 * MINUTE)).toEqual([[100, 150, 200]]);
    expect(heights(PredictionDisplayMode.Cone, 5 * MINUTE)).toEqual([[100, 150]]);
  });

  it("puts each point at its time", () => {
    const [line] = drawnForecast(curves, PredictionDisplayMode.Cob);

    expect(line.map((point) => point.time)).toEqual([at(0), at(5)]);
  });
});

describe("forecastFor", () => {
  const data = { curves } as PredictionData;
  const asked = { show: true, enabled: true, displayMode: PredictionDisplayMode.Lines };

  it("draws the display mode's lines when the options ask for a forecast and there is data", () => {
    expect(forecastFor(asked, data, PredictionDisplayMode.Main)).toEqual(
      drawnForecast(curves, PredictionDisplayMode.Main)
    );
  });

  it("draws the mode it is given, not the options'", () => {
    expect(forecastFor(asked, data, PredictionDisplayMode.Cone)).toEqual(
      drawnForecast(curves, PredictionDisplayMode.Cone)
    );
  });

  it("ends the lines where the window does", () => {
    expect(forecastFor(asked, data, PredictionDisplayMode.Main, 5 * MINUTE)).toEqual([
      curve(100, 110).map((p) => ({ time: new Date(p.timestamp), sgv: p.value, isForecast: true })),
    ]);
  });

  it.each([
    ["the forecast is not shown", { ...asked, show: false }, data],
    ["the viewer turned forecasts off", { ...asked, enabled: false }, data],
    ["there is no data", asked, null],
    ["there are no options", undefined, data],
  ])("draws none when %s", (_name, options, given) => {
    expect(forecastFor(options, given, PredictionDisplayMode.Main)).toBeNull();
  });
});
