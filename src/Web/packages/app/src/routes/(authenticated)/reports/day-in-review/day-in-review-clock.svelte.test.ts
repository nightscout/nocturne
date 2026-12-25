import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { page as pageState } from "$app/state";
import { remoteForm, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const answers = vi.hoisted(() => ({
  day: null as unknown,
  chart: null as unknown,
}));
vi.mock("./data.remote", () => ({
  getDayInReviewData: () => remoteQuery(() => answers.day),
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: () => remoteQuery(() => answers.chart),
}));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: () => remoteQuery(() => null),
  getPredictionStatus: () => remoteQuery(() => ({ available: false })),
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: () => remoteQuery(() => ({ minutes: 0, periods: 0 })),
}));
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => []),
  createInsulin: remoteForm(),
}));
vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => []),
  getNameMatch: () => remoteQuery(() => ({})),
}));

// Closing the dialog goes back in the history, which would leave the test page.
vi.mock("#lib/hooks/dialog-history.svelte.js", () => ({ useDialogHistory: () => {} }));

import { transformChartData } from "@nocturne/charts/core";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import RecordZone from "#lib/test-stubs/RecordZone.test-stub.svelte";
import DayInReview from "./+page.svelte";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const ZONE = "Asia/Kathmandu";
const midnight = Date.parse("2026-03-14T18:15:00Z");
const bolusAt = midnight + 14 * HOUR;

beforeEach(() => {
  timeFormat.current = "24";
  pageState.url = new URL(
    "http://localhost/reports/day-in-review?date=2026-03-15"
  ) as typeof pageState.url;
  pageState.data = {
    effectivePermissions: ["*"],
    reportTimeZone: ZONE,
    user: {},
  };
  answers.day = {
    date: "2026-03-15",
    timeZone: ZONE,
    dateRange: {
      from: new Date(midnight),
      to: new Date(midnight + 24 * HOUR - 1),
    },
    entries: [],
    boluses: [{ id: "b1", mills: bolusAt, insulin: 3, bolusType: "Normal" }],
    carbIntakes: [],
    insulinDelivery: {
      manualBoluses: [{ id: "b1", mills: bolusAt, insulin: 3 }],
      totalBolus: 3,
    },
    apsSnapshots: [{ mills: bolusAt, enacted: true }],
  };
  answers.chart = transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: Array.from({ length: 288 }, (_, i) => ({
      time: midnight + i * 5 * MINUTE,
      sgv: 120,
    })),
  });
});
afterEach(() => {
  timeFormat.current = "12";
  pageState.data = {};
});

it("shows one time for a bolus in the table, the chart and the dialog, on the patient's clock", async () => {
  await page.viewport(1280, 900);
  // No zone from outside: the page must name it.
  await render(RecordZone, {
    component: DayInReview as Component<Record<string, unknown>>,
    given: {},
  });

  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
  const row = page.getByRole("row", { name: /3\.00U/ });
  await expect.element(row.getByRole("cell").first()).toHaveTextContent("14:00");

  const plot = page.getByTestId("glucose-plot");
  const axis = () =>
    Array.from(plot.element().querySelectorAll(".lc-axis text"), (t) => t.textContent ?? "").filter(
      (t) => /^\d\d$/.test(t)
    );
  await expect.poll(axis).toEqual(expect.arrayContaining(["00", "12"]));
  expect(axis()[0]).toBe("00");

  await row.click();
  const dialog = page.getByRole("dialog");
  await expect.element(dialog.getByLabelText("Date & time")).toHaveValue("2026-03-15T14:00");
  await expect.element(dialog.getByText("Mar 15, 14:00")).toBeVisible();
});

it("shows the day on the page's own zone when the browser does not know the one it was cut in", async () => {
  answers.day = { ...(answers.day as object), timeZone: "Mars/Olympus" };
  await render(RecordZone, {
    component: DayInReview as Component<Record<string, unknown>>,
    given: {},
  });

  const row = page.getByRole("row", { name: /3\.00U/ });
  await expect.element(row.getByRole("cell").first()).toHaveTextContent("14:00");
});
