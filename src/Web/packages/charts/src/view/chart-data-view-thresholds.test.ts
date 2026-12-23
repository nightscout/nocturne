import { describe, expect, it } from "vitest";
import { resolveChartThresholds } from "../thresholds.js";
import { transformChartData } from "../transform.js";
import { createChartDataView, type ChartDataViewSource } from "./chart-data-view.svelte.js";

const served = { veryLow: 60, low: 80, high: 160, veryHigh: 220 };
const own = resolveChartThresholds({ low: 90 });

const viewOf = (fields: Partial<ChartDataViewSource>) =>
  createChartDataView({ serverChartData: null, glucoseData: [], ...fields } as ChartDataViewSource);

const data = (thresholds?: Partial<typeof served>) =>
  transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, thresholds });

describe("the thresholds of a view", () => {
  it("are not known until the server's chart data arrives", () => {
    expect(viewOf({}).thresholds).toBeNull();
  });

  it("are the server's once it has, with the shared cuts where it sent none", () => {
    expect(viewOf({ serverChartData: data(served) }).thresholds).toMatchObject(served);
    expect(viewOf({ serverChartData: data({ ...served, low: 0 }) }).thresholds).toMatchObject({
      ...served,
      low: 70,
    });
  });

  it("are the source's own where it has them, also while those are not known", () => {
    const serverChartData = data(served);

    expect(viewOf({ serverChartData, thresholdsOverride: own }).thresholds).toBe(own);
    expect(viewOf({ serverChartData, thresholdsOverride: null }).thresholds).toBeNull();
  });
});
