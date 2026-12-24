import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({
  days: [] as string[],
  excluded: [] as object[],
  delivery: undefined as object | undefined,
}));
vi.mock("./data.remote", () => ({
  getDayInReviewData: (date: string) => {
    asked.days.push(date);
    return remoteQuery(() => ({
      date,
      entries: [],
      boluses: [],
      carbIntakes: [],
      apsSnapshots: [],
      insulinDelivery: asked.delivery,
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
  asked.delivery = undefined;
  vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  pageState.url = new URL("http://localhost/reports/day-in-review") as typeof pageState.url;
  pageState.data = {
    effectivePermissions: ["glucose.read"],
    reportTimeZone: "Pacific/Kiritimati",
  };
});
afterEach(() => {
  vi.useRealTimers();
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

it("says that nothing was recorded on a day with no insulin and no carbs, not 0", async () => {
  asked.delivery = { totalInsulin: 0, manualBolusCount: 0, nothingRecorded: true };
  await render(DayInReview, {});

  await expect
    .element(page.getByText("No insulin and no carbs were recorded on this day."))
    .toBeVisible();
  await expect.element(page.getByText("Total carbs")).not.toBeInTheDocument();
});
