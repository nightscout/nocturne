import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import BasalRatePercentileChart from "./BasalRatePercentileChart.svelte";
import HourlyGlucoseDistributionChart from "./HourlyGlucoseDistributionChart.svelte";
import ScheduledBasalRateChart from "./ScheduledBasalRateChart.svelte";
import TIRStackedChart from "./TIRStackedChart.svelte";
import HourBandStrip from "./hourly-patterns/HourBandStrip.svelte";

const summary = () => page.getByTestId("chart-summary");
const thresholds = { veryLow: 54, low: 70, tightTargetTop: 140, targetTop: 180, veryHigh: 250 };

describe("report chart summaries", () => {
  it("describes the basal percentile chart for a screen reader", async () => {
    const data = Array.from({ length: 24 }, (_, hour) => ({
      hour,
      count: 5,
      p10: 0.4,
      p25: 0.5,
      median: 0.6,
      p75: 0.7,
      p90: 0.8,
    }));
    await render(BasalRatePercentileChart, { props: { data } });

    await expect.element(summary()).toHaveClass("sr-only");
    await expect.element(summary()).toMatchTextContent(/basal rate for each hour of the day/);
  });

  it("describes the hourly glucose distribution with the ranges it draws", async () => {
    const averagedStats = Array.from({ length: 24 }, (_, hour) => ({
      hour,
      count: 10,
      timeInRange: {
        veryLow: 1,
        low: 4,
        tightTarget: 40,
        aboveTightTarget: 30,
        high: 20,
        veryHigh: 5,
      },
    }));
    await render(HourlyGlucoseDistributionChart, { props: { averagedStats, thresholds } });

    await expect.element(summary()).toHaveClass("sr-only");
    await expect
      .element(summary())
      .toMatchTextContent(
        /share of readings in each glucose range.* Ranges, in mg\/dL: <54, 54-70, 70-140, 140-180, 180-250, >250\.$/
      );
  });

  it("names no ranges for an hourly distribution the API sent no edges for", async () => {
    await render(HourlyGlucoseDistributionChart, {
      props: { averagedStats: [{ hour: 0, count: 10, timeInRange: { low: 10, tightTarget: 90 } }] },
    });

    await expect.element(summary()).toMatchTextContent(/as percentages\.$/);
    expect(summary().element().textContent).not.toContain("Ranges");
  });

  it("describes the scheduled basal rate chart", async () => {
    await render(ScheduledBasalRateChart, {
      props: { entries: [{ time: "00:00", timeAsSeconds: 0, value: 0.8 }] },
    });

    await expect.element(summary()).toMatchTextContent(/scheduled basal rate across the day/);
  });

  it("gives the time-in-range bar its served percentages as text", async () => {
    await render(TIRStackedChart, {
      props: {
        percentages: {
          veryLow: 2,
          low: 3,
          target: 70,
          tightTarget: 40,
          high: 15,
          veryHigh: 10,
        },
        orientation: "horizontal",
      },
    });

    await expect
      .element(summary())
      .toMatchTextContent(
        "Time in each glucose range: Very low 2%, Low 3%, In range 70%, High 15%, Very high 10%."
      );
  });

  it("leaves the summary out when the caller already names the bar", async () => {
    await render(TIRStackedChart, {
      props: {
        percentages: {
          veryLow: 2,
          low: 3,
          target: 70,
          tightTarget: 40,
          high: 15,
          veryHigh: 10,
        },
        orientation: "horizontal",
        summary: false,
      },
    });

    await expect.poll(() => summary().elements()).toHaveLength(0);
  });

  it("names each band's share of an hour's readings by its edges", async () => {
    await render(HourBandStrip, {
      props: {
        bands: {
          veryLow: 0,
          low: 10,
          tightTarget: 50,
          aboveTightTarget: 20,
          high: 20,
          veryHigh: 0,
        },
        thresholds,
      },
    });

    await expect
      .element(summary())
      .toMatchTextContent(
        "Share of readings by range, in mg/dL: 54-70 10%, 70-140 50%, 140-180 20%, 180-250 20%."
      );
  });

  it.each([
    ["no bands", undefined, thresholds],
    [
      "only empty bands",
      { veryLow: 0, low: 0, tightTarget: 0, aboveTightTarget: 0, high: 0, veryHigh: 0 },
      thresholds,
    ],
    ["no thresholds to name its bands", { low: 10, tightTarget: 90 }, undefined],
  ])("says nothing of an hour with %s", async (_, bands, edges) => {
    const { container } = await render(HourBandStrip, { props: { bands, thresholds: edges } });

    expect(container.querySelector("[aria-hidden='true']")).not.toBeNull();
    expect(summary().elements()).toHaveLength(0);
  });
});
