import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({
  days: [] as string[],
  excluded: [] as object[],
  boluses: [] as object[],
  snapshots: [] as object[],
}));
vi.mock("./data.remote", () => ({
  getDayInReviewData: (date: string) => {
    asked.days.push(date);
    return remoteQuery(() => ({
      date,
      timeZone: "Pacific/Kiritimati",
      entries: [],
      boluses: asked.boluses,
      carbIntakes: [],
      apsSnapshots: asked.snapshots,
    }));
  },
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: (range: object) => {
    asked.excluded.push(range);
    return remoteQuery(() => ({ minutes: 90, periods: 1 }));
  },
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: () => remoteQuery(() => null) }));
vi.mock("#lib/components/dashboard/glucose-chart/index.js", () => ({ GlucoseChartCard: () => {} }));
vi.mock("#lib/components/reports/RetrospectiveTimeScrubber.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/treatments/TreatmentEditDialog.svelte", () => ({ default: () => {} }));

import DayInReview from "./+page.svelte";

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  pageState.url = new URL("http://localhost/reports/day-in-review") as typeof pageState.url;
  pageState.data = {
    effectivePermissions: ["glucose.read"],
    reportTimeZone: "Pacific/Kiritimati",
  };
});
afterEach(() => {
  vi.useRealTimers();
  asked.boluses = [];
  asked.snapshots = [];
  pageState.data = {};
});

it("opens on the patient's day and says what its figures leave out", async () => {
  await render(DayInReview, {});

  await expect.element(page.getByTestId("excluded-time")).toBeVisible();
  expect(new Set(asked.days)).toEqual(new Set(["2026-03-16"]));
  expect(asked.excluded).toEqual([
    { startDate: "2026-03-15T10:00:00.000Z", endDate: "2026-03-16T10:00:00.000Z" },
  ]);
});

it("shows the times of the treatments and of the loop's decision on the patient's clock", async () => {
  asked.boluses = [{ id: "b1", mills: Date.UTC(2026, 2, 15, 10, 30), insulin: 2 }];
  asked.snapshots = [{ mills: Date.UTC(2026, 2, 15, 10, 45) }];
  await render(DayInReview, {});

  const row = page.getByRole("row").filter({ hasText: "2.00U" });
  await expect.element(row.getByRole("cell").first()).toMatchTextContent(/^\s*(0?0|12):30/);
  await expect.element(page.getByText(/decision at (0?0|12):45/)).toBeVisible();
});
