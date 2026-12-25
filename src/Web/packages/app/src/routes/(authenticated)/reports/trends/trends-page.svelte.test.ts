import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  TimeZoneUnavailableReason,
  TrendBucketSize,
  TrendPeriod,
  type TimeInRangeTrend,
} from "#lib/api/index.js";
import { deferredQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const served = vi.hoisted(() => ({
  trend: undefined as unknown,
  pending: undefined as unknown,
  pendingNote: undefined as unknown,
  asked: [] as unknown[],
  excluded: [] as unknown[],
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getTimeInRangeTrend: (choice: unknown) => {
    served.asked.push(choice);
    return served.pending ?? remoteQuery(() => served.trend);
  },
  getExcludedTime: (range: unknown) => {
    served.excluded.push(range);
    return served.pendingNote ?? remoteQuery(() => ({ minutes: 0, periods: 0 }));
  },
}));
vi.mock("#lib/components/reports/TimeInRangeTrendChart.svelte", async () => ({
  default: (await import("#lib/components/reports/TrendChartStub.test.svelte")).default,
}));

const urlParams = vi.hoisted(() => ({
  period: null as string | null,
  by: null as string | null,
  update: vi.fn(),
}));
vi.mock("runed/kit", () => ({ useSearchParams: () => urlParams }));

import ReportPrintHarness, {
  printContexts,
} from "#lib/components/reports/ReportPrintHarness.test.svelte";
import TrendsPage from "./+page.svelte";

const TREND: TimeInRangeTrend = {
  bucketSize: TrendBucketSize.Month,
  from: "2026-11-01",
  to: "2026-12-25",
  thresholds: { targetBottom: 70, targetTop: 180 },
  buckets: [
    {
      firstDay: "2026-11-01",
      lastDay: "2026-11-30",
      isInProgress: false,
      isLowCoverage: false,
      coveragePercent: 0,
    },
    {
      firstDay: "2026-12-01",
      lastDay: "2026-12-31",
      isInProgress: true,
      isLowCoverage: false,
      coveragePercent: 88.2,
      timeInRange: { target: 71.5, belowRange: 3, aboveRange: 25.5 },
      coefficientOfVariation: 34.2,
      standardDeviation: 54,
    },
  ],
};

const day = () => page.getByRole("radio", { name: "Day" });

describe("Trends report", () => {
  beforeEach(() => {
    served.trend = TREND;
    served.pending = undefined;
    served.pendingNote = undefined;
    printContexts.length = 0;
    served.asked = [];
    served.excluded = [];
    urlParams.period = null;
    urlParams.by = null;
    urlParams.update.mockClear();
    pageState.data = { user: { subjectId: "a" }, effectivePermissions: ["*"] };
  });

  it("asks for three months by week when the address names nothing", async () => {
    await render(TrendsPage);

    expect(served.asked[0]).toEqual({
      period: TrendPeriod.ThreeMonths,
      bucketSize: TrendBucketSize.Week,
    });
    await expect.element(day()).toBeEnabled();
    await expect.element(page.getByText(/Daily bars are available/)).not.toBeInTheDocument();
  });

  it.each([TrendPeriod.SixMonths, TrendPeriod.TwelveMonths])(
    "offers no daily bars for %s, and says why",
    async (period) => {
      urlParams.period = period;
      urlParams.by = TrendBucketSize.Day;
      await render(TrendsPage);

      expect(served.asked[0]).toEqual({ period, bucketSize: TrendBucketSize.Week });
      await expect.element(day()).toBeDisabled();
      await expect
        .element(page.getByText(/Daily bars are available for 6 weeks and 3 months/))
        .toBeVisible();
      await expect
        .element(page.getByRole("link", { name: "Year overview" }))
        .toHaveAttribute("href", "/reports/year-overview");
    }
  );

  it("moves from days to weeks with a period that is too long for days", async () => {
    urlParams.period = TrendPeriod.SixWeeks;
    urlParams.by = TrendBucketSize.Day;
    await render(TrendsPage);

    await page.getByRole("radio", { name: "12 months" }).click();

    expect(urlParams.update).toHaveBeenCalledWith({
      period: TrendPeriod.TwelveMonths,
      by: TrendBucketSize.Week,
    });
  });

  it("gives the served figures, newest first, and none for a month without readings", async () => {
    urlParams.by = TrendBucketSize.Month;
    await render(TrendsPage);

    const rows = page.getByRole("row");
    await expect
      .element(rows.nth(1))
      .toMatchTextContent(/December 2026 \(not finished\).*3.0%.*71.5%.*25.5%.*34.2%.*54.*88%/);
    await expect.element(rows.nth(2)).toMatchTextContent(/November 2026.*–.*–.*–.*–.*–.*0%/);
  });

  it("names the bars by what the answer holds, not by a choice that still loads", async () => {
    urlParams.by = TrendBucketSize.Week;
    await render(TrendsPage);

    await expect.element(page.getByRole("radio", { name: "Week", exact: true })).toBeChecked();
    await expect
      .element(page.getByTestId("trend-chart"))
      .toMatchTextContent("Month: 2026-11-01,2026-12-01");
    await expect.element(page.getByRole("row").nth(2)).toMatchTextContent(/November 2026/);
  });

  it("holds a printout until the figures and the note on excluded time are there", async () => {
    const answer = deferredQuery<unknown>();
    const note = deferredQuery<unknown>();
    served.pending = answer.query;
    served.pendingNote = note.query;
    await render(ReportPrintHarness, { props: { report: TrendsPage } });
    const [print] = printContexts;
    const version = print.preparationVersion;
    let ready = false;
    const prepared = print.prepare().then(() => (ready = true));
    const pause = () => new Promise((resolve) => setTimeout(resolve, 50));

    await pause();
    expect(ready).toBe(false);

    answer.settle(TREND);
    await expect.element(page.getByRole("table")).toBeInTheDocument();
    await pause();
    expect(ready).toBe(false);

    note.settle({ minutes: 0, periods: 0 });
    await prepared;
    // A part that registers meanwhile makes the layout give up the printout.
    expect(print.preparationVersion).toBe(version);
  });

  it("asks for the excluded time of the days that the figures cover", async () => {
    pageState.data.reportTimeZone = "UTC";
    await render(TrendsPage);

    await vi.waitFor(() =>
      expect(served.excluded).toContainEqual({
        startDate: "2026-11-01T00:00:00.000Z",
        endDate: "2026-12-26T00:00:00.000Z",
      })
    );
  });

  it("says why there is no trend without a time zone", async () => {
    served.trend = {
      buckets: [],
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    };
    await render(TrendsPage);

    await expect
      .element(page.getByRole("heading", { name: "This report needs a time zone" }))
      .toBeVisible();
    await expect.element(page.getByText(/No glucose readings/)).not.toBeInTheDocument();
  });

  it("says that a period has no readings in place of an empty chart", async () => {
    served.trend = { ...TREND, buckets: TREND.buckets!.slice(0, 1) };
    await render(TrendsPage);

    await expect.element(page.getByText("No glucose readings in this period")).toBeVisible();
    await expect.element(page.getByRole("table")).not.toBeInTheDocument();
  });
});
