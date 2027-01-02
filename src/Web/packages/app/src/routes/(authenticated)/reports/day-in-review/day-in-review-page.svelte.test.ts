import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({
  days: [] as string[],
  excluded: [] as object[],
  delivery: undefined as object | undefined,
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
const dialog = vi.hoisted(() => ({
  props: undefined as Record<string, unknown> | undefined,
  zone: undefined as { readonly current: string | undefined } | undefined,
}));
vi.mock("#lib/components/treatments/TreatmentEditDialog.svelte", async () => {
  const { getRecordZone } = await import("#lib/hooks/record-zone.svelte.js");
  return {
    default: (_anchor: unknown, props: Record<string, unknown>) => {
      dialog.props = props;
      dialog.zone = getRecordZone();
    },
  };
});
const updateEntry = vi.hoisted(() => vi.fn());
vi.mock("../treatments/data.remote", () => ({
  updateEntry: remoteCommand((input: unknown) => updateEntry(input)),
  createEntry: remoteCommand(vi.fn()),
}));
const goto = vi.hoisted(() => vi.fn(async (_url: string, _options?: unknown) => {}));
const refreshAll = vi.hoisted(() => vi.fn(async () => {}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  refreshAll,
  goto,
}));
const toasts = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock("svelte-sonner", () => ({ toast: toasts }));

import DayInReview from "./+page.svelte";

beforeEach(() => {
  asked.delivery = undefined;
  asked.boluses = [{ id: "b1", mills: Date.UTC(2026, 2, 15, 10, 15), insulin: 4 }];
  vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  pageState.url = new URL("http://localhost/reports/day-in-review") as typeof pageState.url;
  pageState.data = {
    effectivePermissions: ["glucose.read"],
    reportTimeZone: "Pacific/Kiritimati",
  };
});
afterEach(() => {
  vi.useRealTimers();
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

it("names the buttons that change the day", async () => {
  await render(DayInReview, {});

  await page.getByRole("button", { name: "Previous day" }).click();
  expect(goto.mock.lastCall?.[0]).toBe("/reports/day-in-review?date=2026-03-15");
  await page.getByRole("button", { name: "Next day" }).click();
  expect(goto.mock.lastCall?.[0]).toBe("/reports/day-in-review?date=2026-03-17");
});

it("says that nothing was recorded on a day with no insulin and no carbs, not 0", async () => {
  asked.delivery = { totalInsulin: 0, manualBolusCount: 0, nothingRecorded: true };
  await render(DayInReview, {});

  await expect
    .element(page.getByText("No insulin and no carbs were recorded on this day."))
    .toBeVisible();
  await expect.element(page.getByText("Total carbs")).not.toBeInTheDocument();
});

it("shows the times of the treatments and of the loop's decision on the patient's clock", async () => {
  asked.boluses = [{ id: "b1", mills: Date.UTC(2026, 2, 15, 10, 30), insulin: 2 }];
  asked.snapshots = [{ mills: Date.UTC(2026, 2, 15, 10, 45) }];
  await render(DayInReview, {});

  const row = page.getByRole("row").filter({ hasText: "2.00U" });
  await expect.element(row.getByRole("cell").first()).toMatchTextContent(/^\s*(0?0|12):30/);
  await expect.element(page.getByText(/decision at (0?0|12):45/)).toBeVisible();
  await row.getByRole("button", { name: "Edit treatment" }).click();
  await expect.poll(() => dialog.zone?.current).toBe("Pacific/Kiritimati");
});

it("stores a change made in the dialog, and keeps the dialog open when that fails", async () => {
  await render(DayInReview, {});
  await page.getByRole("button", { name: "Edit treatment" }).click();
  await expect.poll(() => dialog.props?.open).toBe(true);
  const save = dialog.props?.onSave as (record: unknown, opened: unknown) => Promise<void>;
  const opened = { kind: "bolus", data: { id: "b1", mills: 0, insulin: 1 } };
  const changed = { kind: "bolus", data: { id: "b1", mills: 0, insulin: 2 } };

  updateEntry.mockRejectedValueOnce(new Error("down"));
  await save(changed, opened);
  expect(toasts.error).toHaveBeenCalledExactlyOnceWith("Failed to update record");
  expect(dialog.props?.open).toBe(true);
  expect(refreshAll).not.toHaveBeenCalled();

  await save(changed, opened);
  expect(updateEntry).toHaveBeenLastCalledWith(
    expect.objectContaining({
      kind: "bolus",
      id: "b1",
      data: expect.objectContaining({ insulin: 2 }),
    })
  );
  expect(dialog.props?.open).toBe(false);
  expect(refreshAll).toHaveBeenCalledOnce();
});
