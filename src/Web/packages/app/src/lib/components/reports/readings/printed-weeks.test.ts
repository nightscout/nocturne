import { beforeEach, describe, expect, it, vi } from "vitest";
import { endOfDay, startOfDay } from "#lib/utils/date-range.js";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({
  ranges: [] as unknown[],
  charts: [] as { startTime: number; endTime: number }[],
  refused: false,
  failsUntilRefresh: false,
}));
/** Its clocks go forward on 8 March 2026. */
const ZONE = "America/New_York";

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (days: { from: string; to: string }) => {
    asked.ranges.push(days);
    return remoteQuery(() => ({
      startDate: startOfDay(days.from, ZONE).toISOString(),
      endDate: endOfDay(days.to, ZONE).toISOString(),
    }));
  },
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: (window: { startTime: number; endTime: number }) => {
    asked.charts.push(window);
    if (asked.failsUntilRefresh) {
      const answer = () =>
        asked.failsUntilRefresh ? Promise.reject(new Error("Timed out")) : Promise.resolve("read");
      return {
        refresh: async () => void (asked.failsUntilRefresh = false),
        then: (...on: Parameters<Promise<string>["then"]>) => answer().then(...on),
      };
    }
    if (asked.refused) return remoteQueryError(new Error("Too long"));
    return remoteQuery(() => `chart from ${new Date(window.startTime).toISOString()}`);
  },
}));

import { printsAsWeeks, readPrintedWeeks, weeksOf } from "./printed-weeks";

beforeEach(() => {
  asked.ranges = [];
  asked.charts = [];
  asked.refused = false;
  asked.failsUntilRefresh = false;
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

describe("printsAsWeeks", () => {
  it.each([
    ["2026-01-07", false],
    ["2026-01-08", true],
  ])("of 1 January to %s is %s", (to, expected) => {
    expect(printsAsWeeks({ from: "2026-01-01", to })).toBe(expected);
  });

  it("does not walk a range of thousands of years", () => {
    const start = performance.now();
    expect(printsAsWeeks({ from: "0001-01-01", to: "9999-12-31" })).toBe(true);
    expect(performance.now() - start).toBeLessThan(100);
  });
});

describe("readPrintedWeeks", () => {
  const range = { from: "2026-02-20", to: "2026-03-09" };

  it("reads each week over the instants of its days, with no gap between them", async () => {
    const weeks = await readPrintedWeeks(range, () => true);

    const [whole, ...charts] = asked.charts;
    expect(charts.map((c) => [new Date(c.startTime), new Date(c.endTime)])).toEqual([
      [new Date("2026-02-20T05:00Z"), new Date("2026-02-27T05:00Z")],
      [new Date("2026-02-27T05:00Z"), new Date("2026-03-06T05:00Z")],
      [new Date("2026-03-06T05:00Z"), new Date("2026-03-10T04:00Z")],
    ]);
    expect(whole).toMatchObject({ startTime: charts[0].startTime, endTime: charts[2].endTime });
    expect(weeks?.[2]).toEqual({
      days: { from: "2026-03-06", to: "2026-03-09" },
      dateRange: { from: "2026-03-06T05:00:00.000Z", to: "2026-03-10T03:59:59.999Z" },
      chart: "chart from 2026-03-06T05:00:00.000Z",
    });
  });

  it("reads no week of a period the server refuses", async () => {
    asked.refused = true;
    await expect(readPrintedWeeks(range, () => true)).rejects.toThrow("Too long");
    expect(asked.charts).toHaveLength(1);
    expect(asked.ranges).toEqual([range]);
  });

  it("asks again for a period whose chart failed on screen", async () => {
    asked.failsUntilRefresh = true;
    expect(await readPrintedWeeks(range, () => true)).toHaveLength(3);
  });

  it("stops reading once the page has moved on", async () => {
    let checks = 0;
    expect(await readPrintedWeeks(range, () => ++checks < 3)).toBeNull();
    expect(asked.charts).toHaveLength(2);
  });
});
