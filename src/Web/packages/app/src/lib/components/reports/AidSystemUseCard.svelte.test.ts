import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import { TimeZoneUnavailableReason, type AidSystemMetrics } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import AidSystemUseCard from "./AidSystemUseCard.svelte";

const metrics = {
  cgmDeviceNames: "Dexcom G7",
  pumpDeviceNames: "Omnipod 5",
  cgmActivePercent: 91.4,
  aidActivePercent: 84.2,
  siteChangeCount: 5,
} as AidSystemMetrics;

describe("AidSystemUseCard", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("writes the target as one range in the viewer's unit", async () => {
    glucoseUnits.current = "mmol";
    await render(AidSystemUseCard, {
      props: {
        metrics: {
          ...metrics,
          targetLow: 70,
          targetHigh: 180,
        } as AidSystemMetrics,
      },
    });

    await expect.element(page.getByText("3.9–10.0 mmol/L", { exact: true })).toBeVisible();
  });

  it("shows the metrics and no note when the time zone resolved", async () => {
    await render(AidSystemUseCard, { props: { metrics } });

    await expect.element(page.getByText("Dexcom G7")).toBeVisible();
    await expect.element(page.getByText(/UTC days/)).not.toBeInTheDocument();
  });

  it.each([
    [TimeZoneUnavailableReason.NotConfigured, /do not have a time zone/],
    [TimeZoneUnavailableReason.LookupFailed, /The time zone of this data did not load/],
    [TimeZoneUnavailableReason.Unrecognised, /does not recognize the time zone/],
  ])("shows the metrics and the UTC note for %s", async (reason, cause) => {
    await render(AidSystemUseCard, {
      props: { metrics: { ...metrics, timeZoneUnavailableReason: reason } as AidSystemMetrics },
    });

    await expect.element(page.getByText("Dexcom G7")).toBeVisible();
    await expect.element(page.getByText("Omnipod 5")).toBeVisible();
    await expect.element(page.getByText("91%")).toBeVisible();
    await expect.element(page.getByText("5", { exact: true })).toBeVisible();
    await expect.element(page.getByText(cause)).toBeVisible();
    await expect.element(page.getByText(/counts device use on UTC days/)).toBeVisible();
  });

  it("says a range that ends before the visible hours has no data", async () => {
    await render(AidSystemUseCard, {
      props: { metrics: { rangeOutsideHistory: true, historyWindowHours: 24 } as AidSystemMetrics },
    });

    await expect
      .element(page.getByText(/The range that you selected ends before the last 24 hours/))
      .toBeVisible();
  });
});
