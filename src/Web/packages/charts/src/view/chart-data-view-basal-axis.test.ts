import { describe, expect, it } from "vitest";
import { transformChartData } from "../transform.js";
import { createChartDataView, createStaticChartView, type ChartDataViewSource } from "./chart-data-view.svelte.js";

const range = { from: new Date(0), to: new Date(6 * 3_600_000) };

describe("the chart view's basal axis", () => {
  it.each([0, 1.7])("is the server's maximum rate, %s U/h", (maxBasalRate) => {
    const view = createStaticChartView({ data: transformChartData({ maxBasalRate }), range });

    expect(view.maxBasalRate).toBe(maxBasalRate);
  });

  it("has no height before the server answers", () => {
    const view = createChartDataView({ serverChartData: null } as unknown as ChartDataViewSource);

    expect(view.maxBasalRate).toBe(0);
  });
});
