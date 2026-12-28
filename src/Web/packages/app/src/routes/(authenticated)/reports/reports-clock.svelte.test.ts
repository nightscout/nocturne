import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createRawSnippet } from "svelte";
import { page as pageState } from "$app/state";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";

const resource = vi.hoisted(() => ({ answer: null as unknown }));
vi.mock("#lib/api/reports.remote.js", () => ({
  getGlucoseGapsReport: vi.fn(),
  getDataQualityReport: vi.fn(),
}));
vi.mock("#lib/api/battery.remote.js", () => ({ getBatteryReportData: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    dateRangeInput: {},
    dayCount: 1,
    startDate: new Date(at),
    endDate: new Date(at),
  }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () => contextQuery(() => resource.answer),
}));

import Actogram from "#lib/components/actogram/Actogram.svelte";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import { servedDay } from "#lib/test-stubs/actogram-days.js";
import BatteryPage from "./battery/+page.svelte";
import GapsPage from "./data-quality/gaps/+page.svelte";
import SensorIntegrityPage from "./data-quality/sensor-integrity/+page.svelte";

const HOUR = 3_600_000;
/** 02:00 on 15 March in Kathmandu, whose clock reads no other zone's minutes. */
const at = Date.parse("2026-03-14T20:15:00Z");
const zoneLine = () => page.getByText("Dates and times are in the Asia/Kathmandu time zone.");

beforeEach(() => {
  timeFormat.current = "24";
  pageState.data = { reportTimeZone: "Asia/Kathmandu" };
});
afterEach(() => {
  timeFormat.current = "12";
  pageState.data = {};
});

describe("for a viewer in another zone than the patient's", () => {
  it("the gaps report is on the patient's clock", async () => {
    resource.answer = {
      lateAfterMinutes: 12,
      coverageNowPercent: 99,
      coverageAtTheTimePercent: 87,
      knownFromMills: at - HOUR,
      notKnown: [{ startMills: at - 3 * HOUR, endMills: at - 2 * HOUR }],
      gaps: [
        { startMills: at, endMills: at + HOUR, durationMinutes: 60, filledAtMills: at + 2 * HOUR },
      ],
    };
    await render(GapsPage, {});

    await expect.element(zoneLine()).toBeVisible();
    await expect.element(page.getByText(/is known from Mar 15, 01:00/)).toBeVisible();
    await expect
      .element(page.getByRole("listitem"))
      .toMatchTextContent(/Mar 14, 23:00 – Mar 15, 00:00/);
    await expect
      .element(page.getByRole("row").nth(1))
      .toMatchTextContent(/Mar 15, 02:00.*Mar 15, 03:00.*Mar 15, 04:00/);
  });

  it("the flagged windows of sensor integrity are on the patient's clock", async () => {
    const cluster = { start: new Date(at).toISOString(), end: new Date(at + HOUR).toISOString() };
    resource.answer = {
      timeZone: "Asia/Kathmandu",
      days: ["2026-03-15"],
      entries: [],
      integrity: { clusters: [cluster], hypoEvents: [{ event: { cluster } }] },
    };
    await render(SensorIntegrityPage, {});

    await expect.element(zoneLine()).toBeVisible();
    await expect.poll(() => page.getByText("Mar 15, 02:00").elements().length).toBe(2);
  });

  it("a charge cycle is on the patient's clock", async () => {
    resource.answer = {
      statistics: [{ device: "phone", readingCount: 1 }],
      cycles: [{ id: "c1", device: "phone", chargeStartMills: at }],
      readings: [{ device: "phone", mills: at, battery: 50 }],
    };
    await render(BatteryPage, {});

    await expect.element(zoneLine()).toBeVisible();
    await expect.element(page.getByText(/Mar 15, 02:00/)).toBeVisible();
  });

  it("a reading of an actogram is on the clock its rows are cut on", async () => {
    await render(Actogram, {
      props: {
        data: [],
        bgData: [{ mills: at, sgv: 120, color: "green" }],
        days: [servedDay("2026-03-14", 345)],
        thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 } as never,
        glucoseMax: 120,
        row: createRawSnippet(() => ({ render: () => "<g></g>" })),
      },
    });

    await userEvent.hover(page.getByTestId("actogram-glucose-reading").first(), { force: true });

    await expect.element(page.getByText("02:00", { exact: true })).toBeVisible();
    await expect.element(zoneLine()).toBeVisible();
  });
});
