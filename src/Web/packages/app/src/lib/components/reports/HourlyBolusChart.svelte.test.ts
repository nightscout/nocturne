import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import HourlyBolusChart from "./HourlyBolusChart.svelte";

const hours = Array.from({ length: 24 }, (_, hour) => ({
  hour,
  manualBolusesPerDay: hour === 8 ? 1.5 : 0,
}));

describe("HourlyBolusChart", () => {
  it("describes the chart for a screen reader", async () => {
    await render(HourlyBolusChart, { hours });

    const summary = page.getByTestId("chart-summary");
    await expect.element(summary).toHaveClass("sr-only");
    await expect
      .element(summary)
      .toMatchTextContent(/manual boluses per day for each hour of the day/);
  });

  it("has no summary when there is nothing to chart", async () => {
    await render(HourlyBolusChart, {
      hours: hours.map((h) => ({ ...h, manualBolusesPerDay: 0 })),
    });

    await expect.element(page.getByText("No bolus data")).toBeVisible();
    expect(page.getByTestId("chart-summary").elements()).toHaveLength(0);
  });
});
