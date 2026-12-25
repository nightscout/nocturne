import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({ ranges: [] as unknown[], charts: [] as unknown[] }));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (days: { from: string; to: string }) => {
    asked.ranges.push(days);
    return remoteQuery(() => ({
      startDate: `${days.from}T04:00:00.000Z`,
      endDate: `${days.to}T03:59:59.999Z`,
    }));
  },
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: (window: { startTime: number }) => {
    asked.charts.push(window);
    return remoteQuery(() => `chart from ${new Date(window.startTime).toISOString()}`);
  },
}));

import { readPrintedWeeks, weeksOf } from "./printed-weeks";

beforeEach(() => {
  asked.ranges = [];
  asked.charts = [];
});

describe("weeksOf", () => {
  it.each([
    ["2026-01-01", "2026-01-01", 1],
    ["2026-01-01", "2026-01-07", 1],
    ["2026-01-01", "2026-01-08", 2],
    ["2026-01-01", "2026-01-14", 2],
    ["2026-01-01", "2026-01-30", 5],
    ["2026-01-01", "2026-03-31", 13],
  ])("splits %s to %s into %i", (from, to, count) => {
    expect(weeksOf({ from, to })).toHaveLength(count);
  });

  it("starts at the first day, leaves no day out and holds the days that are left last", () => {
    expect(weeksOf({ from: "2026-02-20", to: "2026-03-07" })).toEqual([
      { from: "2026-02-20", to: "2026-02-26" },
      { from: "2026-02-27", to: "2026-03-05" },
      { from: "2026-03-06", to: "2026-03-07" },
    ]);
  });
});

describe("readPrintedWeeks", () => {
  const range = { from: "2026-02-20", to: "2026-03-07" };

  it("reads each week's chart over the instants the server gives for its days", async () => {
    const weeks = await readPrintedWeeks(range, () => true);

    expect(asked.ranges).toEqual(weeksOf(range));
    expect(asked.charts).toEqual([
      {
        startTime: Date.parse("2026-02-20T04:00:00Z"),
        endTime: Date.parse("2026-02-26T04:00:00Z"),
        intervalMinutes: 5,
      },
      {
        startTime: Date.parse("2026-02-27T04:00:00Z"),
        endTime: Date.parse("2026-03-05T04:00:00Z"),
        intervalMinutes: 5,
      },
      {
        startTime: Date.parse("2026-03-06T04:00:00Z"),
        endTime: Date.parse("2026-03-07T04:00:00Z"),
        intervalMinutes: 5,
      },
    ]);
    expect(weeks?.[1]).toEqual({
      days: { from: "2026-02-27", to: "2026-03-05" },
      dateRange: { from: "2026-02-27T04:00:00.000Z", to: "2026-03-05T03:59:59.999Z" },
      chart: "chart from 2026-02-27T04:00:00.000Z",
    });
  });

  it("stops reading once the page has moved on", async () => {
    let answers = 0;
    expect(await readPrintedWeeks(range, () => ++answers < 3)).toBeNull();
    expect(asked.ranges).toHaveLength(2);
    expect(asked.charts).toHaveLength(1);
  });
});
