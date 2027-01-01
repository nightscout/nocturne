import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { TimeZoneUnavailableReason, type InsulinDeliveryStatistics } from "#lib/api/index.js";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";

const resource = vi.hoisted(() => ({ current: undefined as unknown }));

vi.mock("#lib/hooks/report-range-read.js", () => ({
  readOverReportRange: vi.fn(),
  allOf: vi.fn(),
  refusedAs: vi.fn(),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () =>
    contextQuery(() => resource.current, {
      date: { from: new Date(2026, 2, 1), to: new Date(2026, 2, 14), dayCount: 14 },
    }),
}));
vi.mock("#lib/components/reports/TIRStackedChart.svelte", async () => ({
  default: (await import("#lib/components/reports/LineChartStub.test.svelte")).default,
}));
vi.mock("#lib/components/ambulatory-glucose-profile/index.js", async () => ({
  AmbulatoryGlucoseProfile: (await import("#lib/components/reports/LineChartStub.test.svelte"))
    .default,
}));
vi.mock("#lib/components/reports/HourlyBolusChart.svelte", async () => ({
  default: (await import("#lib/components/reports/LineChartStub.test.svelte")).default,
}));

import IdpPage from "./+page.svelte";
import { words } from "#lib/test-utils/words.js";

const NOTE = words("place each reading at the local time its device reported");
const BOLUS_HOURS = "This chart cannot show boluses by hour of day.";

function respond(
  timeZoneUnavailableReason?: TimeZoneUnavailableReason,
  insulinDeliveryStats: InsulinDeliveryStatistics = {},
  readingCount = 0
) {
  resource.current = {
    readings: { data: [], pagination: { total: readingCount } },
    hourlyDelivery: { hours: [], timeZoneUnavailableReason },
    insulinDeliveryStats,
    activeSchedules: [],
    rangeAnalytics: {
      analysis: {
        reliability: { meetsReliabilityCriteria: false, daysOfData: 3, recommendedMinimumDays: 14 },
        basicStats: {},
        glycemicVariability: {},
        timeInRange: { percentages: {} },
      },
      averagedStats: [],
      timeZoneUnavailableReason,
    },
    aidSystemMetrics: {},
    dateRange: { from: "2026-03-01", to: "2026-03-14", lastUpdated: "2026-03-14T00:00:00Z" },
  };
}

describe("insulin dosing profile report", () => {
  beforeEach(() => {
    resource.current = undefined;
  });

  it("gives no total for a period with nothing recorded", async () => {
    respond(undefined, { tdd: 0, totalBasalPerDay: 0, nothingRecorded: true });
    await render(IdpPage);

    await expect
      .element(page.getByText("No insulin and no carbs were recorded in this period."))
      .toBeVisible();
    await expect.element(page.getByText(/0\.0 U/)).not.toBeInTheDocument();
  });

  it.each([
    [TimeZoneUnavailableReason.NotConfigured, words("do not have a time zone")],
    [TimeZoneUnavailableReason.Unrecognised, words("does not recognize the time zone")],
    [TimeZoneUnavailableReason.LookupFailed, words("did not load")],
  ])(
    "says why range figures are limited when range analytics carries %s",
    async (reason, sentence) => {
      respond(reason);
      await render(IdpPage);

      await expect.element(page.getByText(NOTE)).toBeVisible();
      await expect.element(page.getByText(sentence)).toBeVisible();
    }
  );

  it("shows no time zone note when range analytics carries no reason", async () => {
    respond();
    await render(IdpPage);

    await expect.element(page.getByText("0 readings")).toBeVisible();
    await expect.element(page.getByText(NOTE)).not.toBeInTheDocument();
    await expect.element(page.getByText(BOLUS_HOURS)).not.toBeInTheDocument();
  });

  it("counts a single reading in the singular", async () => {
    respond(undefined, {}, 1);
    await render(IdpPage);

    await expect.element(page.getByText("1 reading", { exact: true })).toBeVisible();
  });

  it("says the hourly bolus chart cannot be drawn instead of drawing it empty", async () => {
    respond(TimeZoneUnavailableReason.NotConfigured);
    await render(IdpPage);

    await expect.element(page.getByText(BOLUS_HOURS)).toBeVisible();
  });

  it("states the cause once and folds the UTC days into the note when reliability falls short", async () => {
    respond(TimeZoneUnavailableReason.NotConfigured);
    await render(IdpPage);

    await expect
      .element(page.getByText(/Days\s+of\s+data\s+are\s+counted\s+on\s+UTC\s+days\./))
      .toBeVisible();
    await expect.element(page.getByText(/Based on 3 days of data/)).toBeVisible();
    expect(page.getByText(/do not have a time zone/).elements()).toHaveLength(1);
  });
});
