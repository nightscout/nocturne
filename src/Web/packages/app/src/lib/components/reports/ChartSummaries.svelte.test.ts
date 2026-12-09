import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import BasalRatePercentileChart from "./BasalRatePercentileChart.svelte";
import HourlyGlucoseDistributionChart from "./HourlyGlucoseDistributionChart.svelte";
import ScheduledBasalRateChart from "./ScheduledBasalRateChart.svelte";
import TIRStackedChart from "./TIRStackedChart.svelte";

const summary = () => page.getByTestId("chart-summary");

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
    render(BasalRatePercentileChart, { props: { data } });

    await expect.element(summary()).toHaveClass("sr-only");
    await expect
      .element(summary())
      .toHaveTextContent(/basal rate for each hour of the day/);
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
    render(HourlyGlucoseDistributionChart, { props: { averagedStats } });

    await expect.element(summary()).toHaveClass("sr-only");
    await expect
      .element(summary())
      .toHaveTextContent(/share of readings in each glucose range/);
  });

  it("describes the scheduled basal rate chart", async () => {
    render(ScheduledBasalRateChart, {
      props: { entries: [{ time: "00:00", timeAsSeconds: 0, value: 0.8 }] },
    });

    await expect
      .element(summary())
      .toHaveTextContent(/scheduled basal rate across the day/);
  });

  it("gives the time-in-range bar its served percentages as text", async () => {
    render(TIRStackedChart, {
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
      .toHaveTextContent(
        "Time in each glucose range: Very low 2%, Low 3%, In range 70%, High 15%, Very high 10%."
      );
  });

  it("leaves the summary out when the caller already names the bar", async () => {
    render(TIRStackedChart, {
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
});
