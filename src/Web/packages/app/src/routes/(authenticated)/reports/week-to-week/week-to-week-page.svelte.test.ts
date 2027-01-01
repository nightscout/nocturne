import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { TimeZoneUnavailableReason } from "#lib/api/index.js";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";

const setCustomRange = vi.hoisted(() => vi.fn());
const weekday = vi.hoisted(() => ({ current: undefined as unknown }));

vi.mock("layerchart", async () => ({
  LineChart: (await import("#lib/components/reports/LineChartStub.test.svelte")).default,
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getWeekdayAverages: vi.fn(),
}));
vi.mock("#lib/hooks/report-range-read.js", () => ({ readOverReportRange: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    dateRangeInput: {},
    startDate: new Date(2026, 2, 1),
    endDate: new Date(2026, 2, 7),
    fromDay: "2026-03-01",
    toDay: "2026-03-07",
    isDefault: true,
    setCustomRange,
    reset: () => {},
  }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () => contextQuery(() => weekday.current),
}));

import WeekToWeekPage from "./+page.svelte";

const NOTE = /cannot average glucose by weekday and time of day/;
const EMPTY = "No data available for this week";

describe("week-to-week report", () => {
  beforeEach(() => {
    weekday.current = undefined;
  });

  it("shows the time zone note in place of an empty chart when the response carries a reason", async () => {
    weekday.current = {
      slots: [],
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    };
    await render(WeekToWeekPage);

    await expect.element(page.getByText(NOTE)).toBeVisible();
    await expect.element(page.getByText(EMPTY)).not.toBeInTheDocument();
  });

  it("says when the averages rest on readings past the range of the sensor", async () => {
    weekday.current = {
      slots: [{ minuteOfDay: 0, mean: { Monday: 401 } }],
      outsideSensorRange: { belowPercent: 0, abovePercent: 4 },
    };
    await render(WeekToWeekPage);

    await expect.element(page.getByTestId("sensor-range-note")).toBeVisible();
  });

  it("names the buttons that change the week", async () => {
    weekday.current = { slots: [] };
    await render(WeekToWeekPage);

    await page.getByRole("button", { name: "Previous week" }).click();
    expect(setCustomRange).toHaveBeenLastCalledWith("2026-02-22", "2026-02-28");
    await page.getByRole("button", { name: "Next week" }).click();
    expect(setCustomRange).toHaveBeenLastCalledWith("2026-03-08", "2026-03-14");
  });

  it("shows the plain empty state when there are no slots and no reason", async () => {
    weekday.current = { slots: [] };
    await render(WeekToWeekPage);

    await expect.element(page.getByText(EMPTY)).toBeVisible();
    await expect.element(page.getByText(NOTE)).not.toBeInTheDocument();
  });

  it("draws the slots of the envelope without a note", async () => {
    weekday.current = {
      slots: [
        { minuteOfDay: 420, mean: { Monday: 110 } },
        { minuteOfDay: 425, mean: { Monday: 120 } },
      ],
    };
    await render(WeekToWeekPage);

    await expect.element(page.getByTestId("chart-rows")).toMatchTextContent("2");
    await expect.element(page.getByText(EMPTY)).not.toBeInTheDocument();
    await expect.element(page.getByText(NOTE)).not.toBeInTheDocument();
  });
});
