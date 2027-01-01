import {
  pendingQuery,
  remoteQuery,
  remoteQueryError,
  type LiveQueryState,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";

type QueryState = RemoteQueryStub<unknown>;

const queries = vi.hoisted(() => ({
  analysis: undefined as unknown as QueryState,
  epoch: { read: (): number => 0 },
}));

vi.mock("$app/state", () => ({
  page: {
    data: {
      effectivePermissions: ["glucose.read", "reports.read"],
      user: { id: "owner" },
    },
  },
}));
vi.mock("#lib/hooks/report-range-read.js", () => ({
  readOverReportRange: () => queries.analysis,
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    get dateRangeInput() {
      return { epoch: queries.epoch.read() };
    },
    startDate: new Date(2026, 2, 1),
    endDate: new Date(2026, 2, 14),
    dayCount: 14,
  }),
}));
vi.mock("#lib/components/reports/TIRStackedChart.svelte", async () => ({
  default: (await import("#lib/components/reports/LineChartStub.test.svelte")).default,
}));
vi.mock("#lib/components/ambulatory-glucose-profile/index.js", async () => ({
  AmbulatoryGlucoseProfile: (await import("#lib/components/reports/LineChartStub.test.svelte"))
    .default,
}));

import ReportsOverviewPage from "./+page.svelte";

/** The stub's `refresh`, watched, as the tests count how often each query is asked again. */
const watched = (query: QueryState): QueryState => {
  vi.spyOn(query, "refresh");
  return query;
};

const pending = (): QueryState => watched(pendingQuery());

const analysed = (live: LiveQueryState = {}, count = 4321): QueryState =>
  watched(
    remoteQuery(
      () => ({
        analysis: {
          timeInRange: { percentages: { target: 70 } },
          basicStats: { count, mean: 154 },
          glycemicVariability: {},
        },
        averagedStats: [],
        dateRange: {
          from: "2026-03-01",
          to: "2026-03-14",
          lastUpdated: "2026-03-14T00:00:00Z",
        },
      }),
      live
    )
  );

const failed = (message: string): QueryState => watched(remoteQueryError(new Error(message)));

describe("reports overview cards", () => {
  beforeEach(() => {
    queries.analysis = pending();
    queries.epoch.read = () => 0;
  });

  it("shows the count of the statistics once the analysis has landed", async () => {
    let epoch = $state(0);
    queries.epoch.read = () => epoch;
    await render(ReportsOverviewPage);
    await expect
      .element(page.getByRole("status", { name: "Loading the reading count" }))
      .toBeVisible();

    queries.analysis = analysed();
    epoch += 1;
    flushSync();

    await expect.element(page.getByText(/4,321\s+readings/)).toBeVisible();
    await expect
      .element(page.getByRole("status", { name: "Loading the reading count" }))
      .not.toBeInTheDocument();
  });

  it("says once that the analysis failed, and shows no count for it", async () => {
    queries.analysis = failed("The analytics service is down");
    await render(ReportsOverviewPage);

    await expect.element(page.getByText("The analytics service is down")).toBeVisible();
    await expect
      .element(page.getByRole("heading", { level: 1, name: "Reports", exact: true }))
      .toBeVisible();
    expect(page.getByRole("heading", { level: 1 }).elements()).toHaveLength(1);
    await expect.element(page.getByText(/\d readings?\b/)).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("status", { name: "Loading the reading count" }))
      .not.toBeInTheDocument();

    await page.getByRole("button", { name: "Try again" }).click();
    expect(queries.analysis.refresh).toHaveBeenCalledOnce();
  });

  it("does not show the count of the range before beside a range that failed", async () => {
    let epoch = $state(0);
    queries.epoch.read = () => epoch;
    queries.analysis = analysed();
    await render(ReportsOverviewPage);
    await expect.element(page.getByText(/4,321\s+readings/)).toBeVisible();

    queries.analysis = failed("The analytics service is down");
    epoch += 1;
    flushSync();

    await expect.element(page.getByText(/4,321\s+readings/)).not.toBeInTheDocument();
  });

  it("counts a single reading in the singular", async () => {
    queries.analysis = analysed({}, 1);
    await render(ReportsOverviewPage);

    await expect.element(page.getByText(/\b1 reading\b/)).toBeVisible();
  });

  it("keeps the analysis on screen with a status line while a new range loads", async () => {
    queries.analysis = analysed({ loading: () => true });
    await render(ReportsOverviewPage);

    await expect.element(page.getByRole("heading", { name: "Time in range" })).toBeVisible();
    await expect.element(page.getByText("Loading the selected range")).toBeVisible();
    await expect
      .element(page.getByRole("status", { name: "Loading the range analysis" }))
      .not.toBeInTheDocument();
  });

  it("keeps the previous analysis on screen when a new range swaps in a pending query", async () => {
    let epoch = $state(0);
    queries.epoch.read = () => epoch;
    queries.analysis = analysed();
    await render(ReportsOverviewPage);
    await expect.element(page.getByRole("heading", { name: "Time in range" })).toBeVisible();

    queries.analysis = pending();
    epoch += 1;
    flushSync();

    await expect.element(page.getByRole("heading", { name: "Time in range" })).toBeVisible();
    await expect.element(page.getByText("Loading the selected range")).toBeVisible();
    await expect
      .element(page.getByRole("status", { name: "Loading the range analysis" }))
      .not.toBeInTheDocument();
  });
});
