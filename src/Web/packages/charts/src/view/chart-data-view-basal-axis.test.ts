import { describe, expect, it } from "vitest";
import { MissingTherapySetting } from "../enums.js";
import { transformChartData } from "../transform.js";
import {
  createChartDataView,
  createStaticChartView,
  type ChartDataViewSource,
} from "./chart-data-view.svelte.js";

const range = { from: new Date(0), to: new Date(6 * 3_600_000) };
const limits = { maxBasalRate: 1.7, maxIob: 4.2, minIob: -0.6, maxCob: 80 };

describe("the chart view's axis limits", () => {
  it.each([0, 1.7])("has the server's maximum basal rate, %s U/h", (maxBasalRate) => {
    const view = createStaticChartView({
      data: transformChartData({ ...limits, maxBasalRate }),
      range,
    });

    expect(view.maxBasalRate).toBe(maxBasalRate);
  });

  it("has the server's IOB limits", () => {
    const view = createStaticChartView({ data: transformChartData(limits), range });

    expect([view.minIOB, view.maxIOB]).toEqual([-0.6, 4.2]);
  });

  it("has no limit before the server answers", () => {
    const view = createChartDataView({ serverChartData: null } as unknown as ChartDataViewSource);

    expect([view.maxBasalRate, view.maxIOB, view.minIOB]).toEqual([
      undefined,
      undefined,
      undefined,
    ]);
  });
});

describe("the chart view's settings an unknown IOB lacked", () => {
  it.each([[[MissingTherapySetting.InsulinActionTime]], [[]]])(
    "are the server's, %j",
    (iobMissingSettings) => {
      const view = createStaticChartView({
        data: transformChartData({ ...limits, iobMissingSettings }),
        range,
      });

      expect(view.iobMissingSettings).toEqual(iobMissingSettings);
    }
  );

  it("are not claimed before the server answers", () => {
    const view = createChartDataView({ serverChartData: null } as unknown as ChartDataViewSource);

    expect(view.iobMissingSettings).toEqual([]);
  });
});

describe("the chart view's settings an unknown COB lacked", () => {
  it.each([[[MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio]], [[]]])(
    "are the server's, %j",
    (cobMissingSettings) => {
      const view = createStaticChartView({
        data: transformChartData({ ...limits, cobMissingSettings }),
        range,
      });

      expect(view.cobMissingSettings).toEqual(cobMissingSettings);
    }
  );

  it("are not claimed before the server answers", () => {
    const view = createChartDataView({ serverChartData: null } as unknown as ChartDataViewSource);

    expect(view.cobMissingSettings).toEqual([]);
  });
});
