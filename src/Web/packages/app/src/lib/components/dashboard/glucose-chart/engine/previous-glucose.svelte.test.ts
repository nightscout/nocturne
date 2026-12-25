import { describe, expect, it } from "vitest";
import { transformChartData } from "@nocturne/charts/core";
import { createStaticChartView, type ChartDataView } from "@nocturne/charts";

const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => FROM + minutes * 60_000;

describe("findPreviousGlucose", () => {
  it("finds the reading directly before one, given that one's own time", () => {
    let view!: ChartDataView;
    const dispose = $effect.root(() => {
      view = createStaticChartView({
        data: transformChartData({
          maxBasalRate: 0,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          glucoseData: [
            { time: at(0), sgv: 60 },
            { time: at(5), sgv: 39, outsideSensorRange: "Below" },
            { time: at(10), sgv: 50 },
          ],
        }),
        range: { from: new Date(at(0)), to: new Date(at(60)) },
      });
    });
    const { finders } = view;

    expect(finders.findPreviousGlucose(new Date(at(10)))).toMatchObject({
      sgv: 39,
      outsideSensorRange: "Below",
    });
    expect(finders.findPreviousGlucose(new Date(at(5)))?.sgv).toBe(60);
    dispose();
  });
});
