import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";

const { createEntry, updateEntry } = vi.hoisted(() => ({
  createEntry: vi.fn(async (_input: unknown) => ({})),
  updateEntry: vi.fn(async (_input: unknown) => ({})),
}));
const mills = Date.UTC(2026, 2, 1, 8, 30);

vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));
vi.mock("./data.remote", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getTreatmentsData: () =>
      remoteQuery(() => ({
        boluses: [{ id: "b1", mills, insulin: 4, correlationId: "group-1" }],
        carbIntakes: [
          { id: "c1", mills: mills - 60_000, carbs: 45, correlationId: "group-1" },
          { id: "c2", mills: mills - 120_000, carbs: 30, correlationId: "group-2" },
        ],
        bgChecks: [],
        notes: [{ id: "n1", mills: mills - 180_000, text: "Walk" }],
        deviceEvents: [],
        basalInjections: [],
        overrides: [],
        temporaryTargets: [],
        dateRange: { from: "2026-03-01", to: "2026-03-01", dayCount: 1 },
      })),
    deleteLogRecords: vi.fn(),
    createEntry,
    updateEntry,
  };
});
vi.mock("#lib/api/generated/treatmentLogs.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getStats: () => remoteQuery(() => ({ counts: {} })), getDeleted: vi.fn() };
});
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteForm, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getInsulins: () => remoteQuery(() => []), createInsulin: remoteForm() };
});
vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getCatalog: () => remoteQuery(() => []), getNameMatch: () => remoteQuery(() => ({})) };
});
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    dateRangeInput: { from: "2026-03-01", to: "2026-03-01" },
    dateRange: { start: new Date(mills), end: new Date(mills) },
  }),
}));
// Closing the dialog steps browser history back, which in the test runner leaves the test page.
vi.mock("#lib/hooks/dialog-history.svelte.js", () => ({ useDialogHistory: () => {} }));

import { page as pageState } from "$app/state";
import TreatmentsPage from "./+page.svelte";

describe("a row of the treatment log", () => {
  beforeEach(() => {
    createEntry.mockClear();
    updateEntry.mockClear();
    pageState.data = { effectivePermissions: ["*"] };
  });

  it("opens with the records of its own group, and a save updates its record", async () => {
    await render(TreatmentsPage);

    await page.getByRole("cell", { name: "45g", exact: true }).click();
    await overlayFocused();
    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: "4.00U" })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: "30g" })).not.toBeInTheDocument();
    await expect.element(dialog.getByRole("button", { name: "Walk" })).not.toBeInTheDocument();

    await dialog.getByLabelText("Carbs (g)").fill("50");
    await dialog.getByRole("button", { name: "Save changes" }).click();

    await vi.waitFor(() => expect(updateEntry).toHaveBeenCalledOnce());
    expect(updateEntry.mock.calls[0]).toMatchObject([
      { kind: "carbs", id: "c1", data: { carbs: 50 } },
    ]);
    const { unchanged } = (updateEntry.mock.calls[0][0] as { data: { unchanged: string[] } }).data;
    expect(unchanged).toEqual(expect.arrayContaining(["timestamp", "absorptionTime"]));
    expect(unchanged).not.toContain("carbs");
    expect(createEntry).not.toHaveBeenCalled();
  });
});
