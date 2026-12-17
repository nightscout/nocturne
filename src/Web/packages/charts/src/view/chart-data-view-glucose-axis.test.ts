import { describe, expect, it } from "vitest";
import { transformChartData } from "../transform.js";
import { createStaticChartView } from "./chart-data-view.svelte.js";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => FROM + minutes * MINUTE;
const date = (minutes: number) => new Date(at(minutes));
const reading = (minutes: number, sgv: number) => ({
  time: at(minutes),
  sgv,
  direction: "Flat",
  dataSource: "dexcom",
});

function axisMax(
  from: number,
  to: number,
  glucoseData = [reading(10, 120), reading(30, 380)],
) {
  return createStaticChartView({
    data: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData,
      invalidGlucoseData: [reading(20, 450)],
    }),
    range: { from: date(from), to: date(to) },
  }).glucoseAxisMax;
}

describe("the glucose axis of a view", () => {
  it("pads the highest reading in the window, invalid readings included", () => {
    expect(axisMax(0, 60)).toBeCloseTo(450 * 1.05);
  });

  it("follows the window down when the peak is outside it", () => {
    expect(axisMax(25, 60)).toBeCloseTo(380 * 1.05);
    expect(axisMax(0, 15)).toBeCloseTo(250 * 1.05);
  });

  it("counts a reading on either edge of the window", () => {
    expect(axisMax(30, 60)).toBeCloseTo(380 * 1.05);
    expect(axisMax(0, 30)).toBeCloseTo(450 * 1.05);
    expect(axisMax(25, 30)).toBeCloseTo(380 * 1.05);
  });

  it("is null when the window holds no reading", () => {
    expect(axisMax(40, 60)).toBeNull();
  });
});
