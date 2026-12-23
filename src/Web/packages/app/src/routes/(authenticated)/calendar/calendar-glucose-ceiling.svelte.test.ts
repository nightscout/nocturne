import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const now = new Date();
const year = now.getFullYear();
const month = now.getMonth();
const HOUR = 3_600_000;

const day = (dayOfMonth: number, readings: number[]) => {
  const start = new Date(year, month, dayOfMonth).getTime();
  return {
    date: `${year}-${String(month + 1).padStart(2, "0")}-${String(dayOfMonth).padStart(2, "0")}`,
    timestamp: start,
    endTimestamp: start + 24 * HOUR,
    totalReadings: readings.length,
    inRangePercent: 80,
    lowPercent: 5,
    highPercent: 15,
    entries: readings.map((mgdl, i) => ({ mills: start + (i + 1) * HOUR, mgdl })),
  };
};

const punchCard = {
  months: [
    {
      year,
      month,
      days: [day(1, [100, 150]), day(2, [100, 380])],
      summary: { dayCount: 2, totalReadings: 4, inRangePercent: 80, avgGlucose: 140 },
    },
  ],
};

vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getPunchCardData: () => remoteQuery(() => punchCard),
}));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
  getActiveInstances: () => remoteQuery(() => []),
  getInstanceHistory: () => remoteQuery(() => []),
  completeInstance: remoteCommand(() => Promise.resolve()),
}));

vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));

import CalendarPage from "./CalendarPageHarness.test.svelte";

describe("calendar glucose view", () => {
  afterEach(() => {
    localStorage.removeItem("calendar-view-mode");
  });

  it("draws every day against the one ceiling of the month, with no therapy state in the store", async () => {
    localStorage.setItem("calendar-view-mode", "profile");
    const { container } = await render(CalendarPage, {});

    await expect.poll(() => container.querySelectorAll("svg path.lc-area-line").length).toBe(2);
    const [first, second] = [...container.querySelectorAll("svg path.lc-area-line")].map(
      (line) => (line as SVGGraphicsElement).getBBox().height
    );

    expect(second / first).toBeCloseTo((380 - 100) / (150 - 100), 1);
  });
});
