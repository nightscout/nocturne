import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const answers = vi.hoisted(() => ({ range: null as unknown, chart: null as unknown }));
vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: () => remoteQuery(() => answers.range),
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: () => remoteQuery(() => answers.chart),
}));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: () => remoteQuery(() => null),
  getPredictionStatus: () => remoteQuery(() => ({ available: false })),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ fromDay: "2026-03-15", toDay: "2026-03-15" }),
}));

import { transformChartData } from "@nocturne/charts/core";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import ReadingsWithStore from "./ReadingsWithStore.test.svelte";

const MINUTE = 60_000;
const DAY = 24 * 60 * MINUTE;
/** 00:00 on 15 March in Kathmandu, whose clock reads no other zone's minutes. */
const midnight = Date.parse("2026-03-14T18:15:00Z");

beforeEach(() => {
  timeFormat.current = "24";
  pageState.data = { effectivePermissions: ["*"], reportTimeZone: "Asia/Kathmandu", user: {} };
  answers.range = {
    startDate: new Date(midnight).toISOString(),
    endDate: new Date(midnight + DAY - 1).toISOString(),
    reachesToday: false,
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

it("starts the patient's day at 00 on the chart's axis, and names the zone", async () => {
  await page.viewport(1280, 900);
  await render(ReadingsWithStore);

  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
  const plot = page.getByTestId("glucose-plot");
  const hours = () =>
    Array.from(
      plot.element().querySelectorAll(".placement-bottom text"),
      (t) => t.textContent ?? ""
    ).filter((t) => /^\d\d$/.test(t));
  await expect.poll(hours).toEqual(expect.arrayContaining(["00", "12"]));
  expect(hours()[0]).toBe("00");
});
