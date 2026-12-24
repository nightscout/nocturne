import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { contextQuery, remoteCommand, remoteForm } from "#lib/test-stubs/remote-resource.js";

const start = Date.UTC(2026, 0, 5, 9, 0);

const remote = vi.hoisted(() => ({
  withheld: [] as string[],
  submit: vi.fn(),
  refusal: null as string | null,
  bulkDelete: vi.fn(),
  refresh: vi.fn(),
}));
const toasts = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));

vi.mock("svelte-sonner", () => ({ toast: toasts }));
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
        withheld: remote.withheld,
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
    remote.withheld = [];
    pageState.url = new URL("http://localhost/reports/treatments") as typeof pageState.url;
    pageState.data = { effectivePermissions: ["*"] };
  });

  it("offers no change of the records to a viewer who may only read them", async () => {
    pageState.data = { effectivePermissions: ["treatments.read", "glucose.read"] };
    await render(TreatmentsPage);

    await expect.element(rowOf("Jogging")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Add treatment" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Delete" })).not.toBeInTheDocument();
    await expect.element(page.getByRole("checkbox")).not.toBeInTheDocument();
  });

  it("says which kinds of record the access leaves out, and counts none of them", async () => {
    remote.withheld = ["note", "temporaryTarget"];
    await render(TreatmentsPage);

    await expect
      .element(page.getByText("Not available with your access: Notes, Temporary targets"))
      .toBeVisible();
    const notes = page.getByRole("tab", { name: "Notes" });
    await expect.element(notes).not.toMatchTextContent(/\d/);
    await expect.element(page.getByRole("tab", { name: "Overrides" })).toMatchTextContent(/1/);

    await notes.click();
    await expect
      .element(page.getByRole("cell", { name: "Not available with your access" }))
      .toBeVisible();
    await expect.element(page.getByText("No records found.")).not.toBeInTheDocument();
  });

  it("says that there are no records of a kind that is served and empty", async () => {
    await render(TreatmentsPage);

    await page.getByRole("tab", { name: "Notes" }).click();
    await expect.element(page.getByText("No records found.")).toBeVisible();
    await expect.element(page.getByText(/Not available/)).not.toBeInTheDocument();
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
  });

  it("says that a refused delete failed, and keeps the dialog", async () => {
    remote.refusal = "The entry was not deleted.";
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.poll(() => toasts.error.mock.calls).toEqual([["The entry was not deleted."]]);
    expect(toasts.success).not.toHaveBeenCalled();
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
  });
});
