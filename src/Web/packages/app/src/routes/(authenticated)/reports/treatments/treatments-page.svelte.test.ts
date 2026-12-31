import { shownAddress } from "#lib/navigation/shown-address.js";
import { livePage } from "#lib/test-stubs/live-page.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { contextQuery, remoteCommand } from "#lib/test-stubs/remote-resource.js";

const start = Date.UTC(2026, 0, 5, 9, 0);

const remote = vi.hoisted(() => ({
  withheld: [] as string[],
  remove: vi.fn(),
  refresh: vi.fn(),
}));
type ToastOptions = { action: { label: string; onClick: () => Promise<void> } };
const toasts = vi.hoisted(() => ({
  said: vi.fn((_message: string, _options: ToastOptions) => {}),
  success: vi.fn(),
  error: vi.fn(),
}));
const log = vi.hoisted(() => ({ boluses: 1, overrides: 1 }));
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
  deleteLogRecords: remoteCommand((items) => remote.remove(items)),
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
  DeletedRecords: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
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
        boluses: Array.from({ length: log.boluses }, (_, i) => ({
          id: `bolus-${i + 1}`,
          insulin: 3,
          mills: start + i,
        })),
        overrides: [
          { id: "override-1", state: "Custom", givenName: "Jogging", startMills: start - 60_000 },
        ].slice(0, log.overrides),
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

import { page as pageState } from "$app/state";
import TreatmentsPage from "./+page.svelte";

const rowOf = (text: string) => page.getByTestId("treatment-row").filter({ hasText: text });
const dialog = page.getByRole("dialog");

describe("Treatment Log page", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    Object.assign(log, { boluses: 1, overrides: 1 });
    pageState.url = new URL("http://localhost/reports/treatments");
    remote.remove.mockReset();
    remote.withheld = [];
    pageState.url = new URL("http://localhost/reports/treatments") as typeof pageState.url;
    pageState.shallow = null;
    pageState.data = { effectivePermissions: ["*"] };
    vi.spyOn(console, "error").mockImplementation(() => {});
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

  it.each([
    [1, "1 record", /from 1 record between/],
    [2, "2 records", /from 2 records between/],
  ])("counts %i records", async (boluses, header, footer) => {
    Object.assign(log, { boluses, overrides: 0 });
    await render(TreatmentsPage, {});

    await expect.element(page.getByText(header, { exact: true })).toBeVisible();
    await expect.element(page.getByText(footer)).toBeVisible();
  });

  it("counts the records it shows on paper out of all of them", async () => {
    Object.assign(log, { boluses: 1, overrides: 0 });
    pageState.url = new URL("http://localhost/reports/treatments?search=bolus");
    await render(TreatmentsPage, {});

    await expect.element(page.getByText(/^\s*Showing\s+\d of\s+1 record\b/)).toBeInTheDocument();
  });

  it("shows the deleted records in place of the log, and goes back", async () => {
    pageState.data = { effectivePermissions: ["treatments.readwrite"] };
    await render(TreatmentsPage);

    await page.getByRole("button", { name: "Deleted records" }).click();
    await expect.element(rowOf("Jogging")).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Back to the log" }).click();

    await expect.element(rowOf("Jogging")).toBeVisible();
  });

  it("opens the deleted records from the address, for a viewer who can restore one", async () => {
    pageState.url = new URL("http://localhost/reports/treatments?view=deleted");
    pageState.data = { effectivePermissions: ["treatments.readwrite"] };
    const { unmount } = await render(TreatmentsPage);
    await expect.element(page.getByRole("button", { name: "Back to the log" })).toBeVisible();
    await unmount();

    pageState.data = { effectivePermissions: ["treatments.read"] };
    await render(TreatmentsPage);
    await expect.element(rowOf("Jogging")).toBeVisible();
    pageState.url = new URL("http://localhost/reports/treatments");
  });

  it("keeps each filter in the address when another one changes, and opens on them again", async () => {
    livePage("http://localhost/reports/treatments");
    const { unmount } = await render(TreatmentsPage);

    await page.getByRole("tab", { name: /Insulin/ }).click();
    await page.getByLabelText("Search", { exact: true }).fill("3");
    await expect
      .poll(() => Object.fromEntries(shownAddress().searchParams))
      .toEqual({ category: "bolus", search: "3" });
    await unmount();

    await render(TreatmentsPage);
    await expect.element(page.getByLabelText("Search", { exact: true })).toHaveValue("3");
    await expect
      .element(page.getByRole("tab", { name: /Insulin/ }))
      .toHaveAttribute("aria-selected", "true");
  });

  it("takes every filter out of the address when the filters are cleared", async () => {
    livePage("http://localhost/reports/treatments?days=7&category=bolus&search=nothing");
    await render(TreatmentsPage);

    await page.getByRole("button", { name: "Clear filters" }).first().click();

    await expect.poll(() => shownAddress().search).toBe("?days=7");
    await expect.element(rowOf("Jogging")).toBeVisible();
  });

  it("drops a link to a record that is not in the range, and keeps the filters", async () => {
    livePage("http://localhost/reports/treatments?category=bolus&edit=bolus:gone");
    await render(TreatmentsPage);

    await expect.poll(() => shownAddress().search).toBe("?category=bolus");
  });

  it("offers no deleted records to a viewer who can restore none", async () => {
    pageState.data = { effectivePermissions: ["treatments.read", "reports.read"] };
    await render(TreatmentsPage);

    await expect.element(rowOf("Jogging")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Deleted records" }))
      .not.toBeInTheDocument();
  });

  it("deletes an override from its row once the person confirms", async () => {
    remote.remove.mockResolvedValue([null]);
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await expect.element(dialog).toMatchTextContent(/Overrides/);
    await expect.element(dialog).toMatchTextContent(/Jogging · No end/);
    await expect.element(dialog).toMatchTextContent(/does not stop an override/);
    expect(remote.remove).not.toHaveBeenCalled();

    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => remote.remove.mock.calls)
      .toEqual([[[{ id: "override-1", kind: "override" }]]]);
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
    remote.remove.mockResolvedValue([{ status: 400 }]);
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => toasts.error.mock.calls)
      .toEqual([["Nocturne did not delete an override. Try again."]]);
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
    remote.remove.mockResolvedValue([null, null]);
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await expect.element(dialog).toMatchTextContent(/does not stop an override/);
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => remote.remove.mock.calls)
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
    remote.remove.mockResolvedValue([null, { status: 400 }]);
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => toasts.error.mock.calls)
      .toEqual([["Nocturne did not delete an override. Try again."]]);
    const [message, { action }] = toasts.said.mock.calls[0];
    expect(message).toBe("Deleted 3 U");
    await action.onClick();
    expect(restored.mock.calls).toEqual([["bolus", ["bolus-1"]]]);
    await expect.element(dialog).toMatchTextContent(/Delete 1 record/);
  });

  it("offers no Undo when no selected record went", async () => {
    remote.remove.mockResolvedValue([{ status: 400 }, { status: 400 }]);
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect
      .poll(() => toasts.error.mock.calls)
      .toEqual([["Nocturne did not delete 3 U and an override. Try again."]]);
    expect(toasts.said).not.toHaveBeenCalled();
  });

  it("offers the Undo of records whose delete worked but whose answer was lost", async () => {
    remote.remove
      .mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockResolvedValueOnce([{ status: 404 }, null]);
    await render(TreatmentsPage);

    await page.getByRole("checkbox", { name: "Select all" }).click();
    await page.getByRole("button", { name: /Delete selected/ }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();
    await expect
      .poll(() => toasts.error.mock.calls)
      .toEqual([["Nocturne could not confirm that it deleted 3 U and an override. Try again."]]);
    expect(remote.refresh).toHaveBeenCalled();
    expect(toasts.said).not.toHaveBeenCalled();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.element(dialog).not.toBeInTheDocument();
    const [message, { action }] = toasts.said.mock.calls[0];
    expect(message).toBe("Deleted an override and 3 U");
    await action.onClick();
    expect(restored.mock.calls).toHaveLength(2);
  });

  it("offers no Undo of a record that another device deleted", async () => {
    remote.remove.mockResolvedValue([{ status: 404 }]);
    await render(TreatmentsPage);

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();
    await dialog.getByRole("button", { name: "Delete" }).click();

    await expect.element(dialog).not.toBeInTheDocument();
    expect(toasts.success).toHaveBeenCalledWith("This entry is not stored.");
    expect(toasts.said).not.toHaveBeenCalled();
    expect(remote.refresh).toHaveBeenCalled();
  });
});
