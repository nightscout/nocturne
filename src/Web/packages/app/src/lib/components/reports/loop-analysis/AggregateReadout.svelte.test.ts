import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { SensorRangeSide } from "#lib/api/index.js";
import AggregateReadout from "./AggregateReadout.svelte";

const value = { p10: 90, p25: 100, p50: 180, p75: 401, p90: 401, mean: 210, n: 4 };
const props = { value, format: String, counts: "readings" as const };

describe("AggregateReadout", () => {
  it("says HIGH for the percentiles that are stand-ins, and marks the mean", async () => {
    const past = {
      ...value,
      outsideSensorRange: { p75: SensorRangeSide.Above, p90: SensorRangeSide.Above },
      meanIsEstimate: true,
    };
    await render(AggregateReadout, { ...props, value: past });

    const cells = () => [...document.querySelectorAll("td")].map((c) => c.textContent?.trim());
    await expect.poll(cells).toEqual(["HIGH", "HIGH", "180", "100", "90", "≈210", "4 readings"]);
    await expect.element(page.getByText(/≈ shows an estimate/)).toBeVisible();
  });

  it("shows measured figures as numbers alone, with no note", async () => {
    await render(AggregateReadout, props);

    await expect.element(page.getByRole("cell", { name: "210", exact: true })).toBeVisible();
    expect(page.getByText(/≈/).query()).toBeNull();
  });

  it("explains the mark of a comparison only where it is shown", async () => {
    const comparison = { ...value, meanIsEstimate: true };
    const { rerender } = await render(AggregateReadout, { ...props, comparison });
    await expect.element(page.getByRole("cell", { name: "210", exact: true })).toBeVisible();
    expect(page.getByText(/≈/).query()).toBeNull();

    await rerender({ ...props, comparison, showComparison: true });
    await expect.element(page.getByRole("cell", { name: "≈210", exact: true })).toBeVisible();
    await expect.element(page.getByText(/≈ shows an estimate/)).toBeVisible();
  });
});
