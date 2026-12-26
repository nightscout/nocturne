import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { HourlyComparison, SensorRangeSide } from "#lib/api/index.js";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";

const hour = (at: number, over: object) => ({
  hour: at,
  count: 12,
  dayCount: 3,
  isRanked: true,
  inRange: 50,
  belowRange: 0,
  aboveRange: 50,
  median: 180,
  percentiles: { p25: 120, p75: 240 },
  timeInRange: {},
  ...over,
});

const report = {
  comparison: HourlyComparison.Ranked,
  hours: [
    hour(0, {
      median: 401,
      percentiles: {
        p25: 250,
        p75: 401,
        outsideSensorRange: { p50: SensorRangeSide.Above, p75: SensorRangeSide.Above },
      },
    }),
    hour(1, {}),
  ],
  outsideSensorRange: { belowPercent: 0, abovePercent: 25 },
  bestHours: [],
  worstHours: [],
  mostBelowRangeHours: [],
};

vi.mock("#lib/components/reports/hourly-patterns/HourlyGlance.svelte", async () => ({
  default: (await import("#lib/components/reports/year-overview/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/hourly-patterns/HourlyRangeBars.svelte", async () => ({
  default: (await import("#lib/components/reports/year-overview/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getHourlyPatterns: vi.fn(),
}));
vi.mock("#lib/hooks/report-range-read.js", () => ({ readOverReportRange: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    dateRangeInput: {},
    startDate: new Date(2026, 2, 1),
    endDate: new Date(2026, 2, 7),
  }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () =>
    contextQuery(() => report, {
      date: { from: new Date(2026, 2, 1), to: new Date(2026, 2, 7), dayCount: 7 },
    }),
}));

import HourlyStatsPage from "./+page.svelte";

describe("the table of every hour", () => {
  it("says HIGH only for a middle reading or an end of the middle half that is past the range", async () => {
    await render(HourlyStatsPage);

    await expect.element(page.getByRole("cell", { name: "HIGH", exact: true })).toBeVisible();
    await expect.element(page.getByRole("cell", { name: "250–HIGH", exact: true })).toBeVisible();
    await expect.element(page.getByRole("cell", { name: "180", exact: true })).toBeVisible();
    await expect.element(page.getByText("401")).not.toBeInTheDocument();
    await expect.element(page.getByTestId("sensor-range-note")).toBeVisible();
  });
});
