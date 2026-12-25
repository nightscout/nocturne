import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { contextQuery, remoteCommand, remoteForm } from "#lib/test-stubs/remote-resource.js";

const start = Date.UTC(2026, 0, 5, 9, 0);

const remote = vi.hoisted(() => ({
  submit: vi.fn(),
  refusal: null as string | null,
  bulkDelete: vi.fn(),
  refresh: vi.fn(),
}));
type ToastOptions = { action: { label: string; onClick: () => Promise<void> } };
const toasts = vi.hoisted(() => ({
  said: vi.fn((_message: string, _options: ToastOptions) => {}),
  success: vi.fn(),
  error: vi.fn(),
}));
const restored = vi.hoisted(() => vi.fn(async (_kind: string, _ids: string[]) => ({})));

vi.mock("svelte-sonner", () => ({
  toast: Object.assign(toasts.said, { success: toasts.success, error: toasts.error }),
}));
vi.mock("#lib/api/generated/bolus.generated.remote.js", () => ({
  bulkRestore: (ids: string[]) => restored("bolus", ids),
}));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  bulkRestoreStateSpans: (ids: string[]) => restored("stateSpan", ids),
}));
vi.mock("./data.remote", () => ({
  getTreatmentsData: vi.fn(),
  deleteEntryForm: remoteForm(
    {
      "~standard": {
        version: 1,
        vendor: "test",
        validate: (value: unknown) =>
          remote.refusal ? { issues: [{ message: remote.refusal }] } : { value },
      },
    } as never,
    (data: unknown) => remote.submit(data)
  ),
  bulkDeleteEntries: remoteCommand((items) => remote.bulkDelete(items)),
  updateEntry: remoteCommand(vi.fn()),
  createEntry: remoteCommand(vi.fn()),
}));
vi.mock("#lib/api/generated/treatmentLogs.generated.remote.js", () => ({ getStats: vi.fn() }));
vi.mock("#lib/components/treatments/index.js", async () => ({
  TreatmentsDataTable: (await import("#lib/components/treatments/TreatmentsDataTable.svelte"))
    .default,
  TreatmentCategoryTabs: (await import("#lib/components/treatments/TreatmentCategoryTabs.svelte"))
    .default,
  TreatmentEditDialog: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
  TreatmentStatsCard: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
const noteTreatmentWrite = vi.hoisted(() => vi.fn());
vi.mock("#lib/stores/realtime-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/realtime-store.svelte.js")>()),
  tryGetRealtimeStore: () => ({ noteTreatmentWrite }),
}));
vi.mock("#lib/reports/document-answers.svelte.js", () => ({
  documentAnswers: () => ({ over: () => vi.fn() }),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () =>
    contextQuery(
      () => ({
        boluses: [{ id: "bolus-1", insulin: 3, mills: start }],
        overrides: [
          { id: "override-1", state: "Custom", givenName: "Jogging", startMills: start - 60_000 },
        ],
        temporaryTargets: [],
        dateRange: { from: "2026-01-01", to: "2026-01-07", dayCount: 7 },
      }),
      {
        date: { from: new Date(start), to: new Date(start) } as never,
        refresh: () => remote.refresh(),
      }
    ),
}));

import TreatmentsPage from "./+page.svelte";

const rowOf = (text: string) => page.getByTestId("treatment-row").filter({ hasText: text });
const dialog = page.getByRole("dialog");

describe("Treatment Log page", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    remote.refusal = null;
  });

  it("deletes an override from its row once the person confirms", async () => {
    remote.submit.mockResolvedValue({ success: true });
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await expect.element(dialog).toMatchTextContent(/Overrides/);
    await expect.element(dialog).toMatchTextContent(/Jogging · No end/);
    await expect.element(dialog).toMatchTextContent(/does not stop an override/);
    expect(remote.submit).not.toHaveBeenCalled();

    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.poll(() => remote.submit.mock.calls.length).toBe(1);
    expect(remote.submit.mock.calls[0][0]).toMatchObject({
      entryId: "override-1",
      entryKind: "override",
    });
    await expect.element(dialog).not.toBeInTheDocument();
    expect(remote.refresh).toHaveBeenCalled();
    expect(noteTreatmentWrite).toHaveBeenCalledOnce();
    const [message, { action }] = toasts.said.mock.calls[0];
    expect([message, action.label]).toEqual(["Deleted an override", "Undo"]);
    await action.onClick();
    expect(restored.mock.calls).toEqual([["stateSpan", ["override-1"]]]);
    expect(noteTreatmentWrite).toHaveBeenCalledTimes(2);
  });

  it("says that a refused delete failed, and keeps the dialog", async () => {
    remote.refusal = "The entry was not deleted.";
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.poll(() => toasts.error.mock.calls).toEqual([["The entry was not deleted."]]);
    expect(toasts.said).not.toHaveBeenCalled();
    await expect.element(dialog).toBeInTheDocument();
  });

  it("says nothing of a running override when a bolus is deleted", async () => {
    await render(TreatmentsPage);

    await rowOf("Bolus").getByRole("button", { name: "Delete" }).click();

    await expect.element(dialog).toBeInTheDocument();
    await expect.element(dialog).not.toMatchTextContent(/does not stop an override/);
  });

  it("deletes an override among the selected records", async () => {
    remote.bulkDelete.mockResolvedValue({
      success: true,
      deletedEntryIds: ["bolus-1", "override-1"],
    });
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await expect.element(dialog).toMatchTextContent(/does not stop an override/);
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => remote.bulkDelete.mock.calls)
      .toEqual([
        [
          [
            { id: "bolus-1", kind: "bolus" },
            { id: "override-1", kind: "override" },
          ],
        ],
      ]);
    await expect.poll(() => toasts.said.mock.calls.length).toBe(1);
    expect(toasts.said.mock.calls[0][0]).toBe("Deleted 3 U and an override");
  });

  it("offers the Undo of only the selected records that went", async () => {
    remote.bulkDelete.mockResolvedValue({
      success: false,
      deletedEntryIds: ["bolus-1"],
      failedEntryIds: ["override-1"],
    });
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.poll(() => toasts.error.mock.calls).toEqual([["1 entry was not deleted."]]);
    const [message, { action }] = toasts.said.mock.calls[0];
    expect(message).toBe("Deleted 3 U");
    await action.onClick();
    expect(restored.mock.calls).toEqual([["bolus", ["bolus-1"]]]);
    await expect.element(dialog).toMatchTextContent(/Delete 1 record/);
  });

  it("offers no Undo when no selected record went", async () => {
    remote.bulkDelete.mockResolvedValue({
      success: false,
      deletedEntryIds: [],
      failedEntryIds: ["bolus-1", "override-1"],
    });
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.poll(() => toasts.error.mock.calls).toEqual([["2 entries were not deleted."]]);
    expect(toasts.said).not.toHaveBeenCalled();
  });
});
