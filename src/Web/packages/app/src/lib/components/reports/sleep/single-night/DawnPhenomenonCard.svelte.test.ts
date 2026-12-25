import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { SensorRangeSide } from "#lib/api/index.js";
import DawnPhenomenonCard from "./DawnPhenomenonCard.svelte";

const change = { troughBg: 100, peakBg: 401, deltaBg: 301, rateOfClimbPerHour: 150 };

describe("DawnPhenomenonCard", () => {
  it("says HIGH for a peak past the range of the sensor, and marks the change as an estimate", async () => {
    await render(DawnPhenomenonCard, {
      dawnPhenomenon: {
        ...change,
        peakOutsideSensorRange: SensorRangeSide.Above,
        changeIsEstimate: true,
      },
    });

    await expect
      .element(page.getByRole("paragraph"))
      .toHaveTextContent("Trough 100 → peak HIGH");
    await expect.element(page.getByText("≈+301 mg/dL", { exact: true })).toBeVisible();
    await expect.element(page.getByText("≈+150 mg/dL/h", { exact: true })).toBeVisible();
  });

  it("shows measured figures as numbers alone", async () => {
    await render(DawnPhenomenonCard, { dawnPhenomenon: change });

    await expect
      .element(page.getByRole("paragraph"))
      .toHaveTextContent("Trough 100 → peak 401");
    await expect.element(page.getByText("+301 mg/dL", { exact: true })).toBeVisible();
  });
});
