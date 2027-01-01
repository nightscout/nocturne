import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const hoisted = vi.hoisted(() => ({
  asked: {} as Record<string, unknown[]>,
  dayCount: 14,
  delivery: {} as Record<string, unknown>,
}));

vi.mock("#lib/api/reports.remote.js", () => {
  const read = (name: string, served: unknown) => (input: unknown) => {
    (hoisted.asked[name] ??= []).push(input);
    return remoteQuery(() => (typeof served === "function" ? served() : served));
  };
  return {
    getInsulinDeliveryReport: read("insulinDelivery", () => hoisted.delivery),
    getDailyBasalBolusReport: read("dailyBasalBolus", {}),
    getHourlyDeliveryReport: read("hourlyDelivery", {}),
  };
});

vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    fromDay: "2025-06-01",
    toDay: "2025-06-14",
    startDate: new Date(2025, 5, 1),
    endDate: new Date(2025, 5, 14, 23, 59, 59, 999),
    dayCount: hoisted.dayCount,
  }),
}));

vi.mock("#lib/components/reports/BasalBolusRatioChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/InsulinDeliveryChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import InsulinDeliveryPage from "./+page.svelte";

describe("insulin delivery report", () => {
  beforeEach(() => {
    hoisted.asked = {};
    hoisted.dayCount = 14;
    hoisted.delivery = {
      tdd: 40,
      manualBolusCount: 3,
      insulinEventCount: 9,
      basalPercent: 48,
      bolusPercent: 52,
    };
  });

  it("shows units and says why, but no split, when a share lacks the basal schedule", async () => {
    hoisted.delivery = {
      tdd: 22,
      totalBasal: 2,
      manualBolusCount: 3,
      basalScheduleWithheldHours: 20,
    };
    await render(InsulinDeliveryPage);

    await expect.element(page.getByText("22.0", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/basal schedule is not shared/)).toBeVisible();
    await expect.element(page.getByText("%", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText(/^0\s?%$/)).not.toBeInTheDocument();
  });

  it("gives no total for a period with nothing recorded", async () => {
    hoisted.delivery = { tdd: 0, nothingRecorded: true };
    await render(InsulinDeliveryPage);

    await expect.element(page.getByText("No insulin data available")).toBeVisible();
    await expect.element(page.getByText("Avg TDD")).not.toBeInTheDocument();
  });

  it("asks every read for the picked days, leaving the instants to the server's reading of the patient's zone", async () => {
    await render(InsulinDeliveryPage);

    await expect.element(page.getByText("Avg TDD")).toBeVisible();
    for (const asked of Object.values(hoisted.asked)) {
      expect(asked.at(-1)).toEqual({ from: "2025-06-01", to: "2025-06-14" });
    }
    expect(Object.keys(hoisted.asked).sort()).toEqual([
      "dailyBasalBolus",
      "hourlyDelivery",
      "insulinDelivery",
    ]);
  });

  it.each([
    [1, "1 insulin event", /from\s+1 manual bolus between/],
    [3, "3 insulin events", /from\s+3 manual boluses between/],
  ])("counts %i insulin events and boluses", async (count, events, boluses) => {
    Object.assign(hoisted.delivery, { manualBolusCount: count, insulinEventCount: count });
    await render(InsulinDeliveryPage);

    await expect.element(page.getByText(events, { exact: true })).toBeVisible();
    await expect.element(page.getByText(boluses)).toBeVisible();
  });

  it.each([
    [14, "14 days", "Over 14 days"],
    [1, "1 day", "Over 1 day"],
  ])("writes a period of %i as %s and the bolus count as %s", async (dayCount, period, over) => {
    hoisted.dayCount = dayCount;
    await render(InsulinDeliveryPage);

    await expect.element(page.getByText(period, { exact: true }).first()).toBeVisible();
    await expect.element(page.getByText(over, { exact: true })).toBeVisible();
  });
});
