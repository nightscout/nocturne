import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  contextQuery,
  remoteCommand,
  remoteForm,
  remoteQuery,
} from "#lib/test-stubs/remote-resource.js";

const at = Date.parse("2026-03-14T20:15:00Z"); // 02:00 on 15 March in Kathmandu.

const remote = vi.hoisted(() => ({ update: vi.fn(), create: vi.fn() }));
vi.mock("./data.remote", () => ({
  getTreatmentsData: vi.fn(),
  deleteLogRecords: remoteCommand(vi.fn()),
  updateEntry: remoteCommand((input) => remote.update(input)),
  createEntry: remoteCommand((input) => remote.create(input)),
}));
vi.mock("#lib/api/generated/treatmentLogs.generated.remote.js", () => ({
  getStats: vi.fn(),
  getDeleted: () =>
    remoteQuery(() => ({
      records: [
        {
          kind: "Note",
          id: "note-2",
          deletedAt: new Date(at + 3_600_000).toISOString(),
          note: { id: "note-2", text: "Walk", mills: at },
        },
      ],
      hasMore: false,
    })),
}));
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => []),
  createInsulin: remoteForm(),
}));
vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => []),
  getNameMatch: () => remoteQuery(() => ({})),
}));
// Closing the dialog goes back in the history, which would leave the test page.
vi.mock("#lib/hooks/dialog-history.svelte.js", () => ({ useDialogHistory: () => {} }));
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
        notes: [{ id: "note-1", text: "Pizza", mills: at, utcOffset: 345 }],
        dateRange: { from: "2026-03-15", to: "2026-03-15", dayCount: 1 },
      }),
      { date: { from: new Date(at), to: new Date(at) } as never }
    ),
}));

import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import TreatmentsPage from "./+page.svelte";

const row = () => page.getByTestId("treatment-row");
const dialog = () => page.getByRole("dialog");

beforeEach(() => {
  timeFormat.current = "24";
  pageState.url = new URL("http://localhost/reports/treatments") as typeof pageState.url;
  remote.update.mockReset().mockResolvedValue(undefined);
  remote.create.mockReset().mockResolvedValue(undefined);
  pageState.data = {
    effectivePermissions: ["*"],
    reportTimeZone: "Asia/Kathmandu",
    user: {},
  };
});
afterEach(() => {
  timeFormat.current = "12";
  pageState.data = {};
});

it("shows and stores one time for a record, on the patient's clock", async () => {
  await render(TreatmentsPage);

  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
  await expect.element(row()).toMatchTextContent(/Mar 15, 02:00/);

  await row().click();
  const input = dialog().getByLabelText("Date & time");
  await expect.element(input).toHaveValue("2026-03-15T02:00");
  await input.fill("2026-03-15T03:00");
  await dialog().getByRole("button", { name: "Save changes" }).click();

  await expect.poll(() => remote.update.mock.calls.length).toBe(1);
  expect(remote.update.mock.calls[0][0].data.timestamp).toBe("2026-03-14T21:15:00.000Z");
});

it("names the same time where it asks to delete the record", async () => {
  await render(TreatmentsPage);

  await row().getByRole("button", { name: "Delete" }).click();

  await expect.element(dialog()).toMatchTextContent(/Time: Mar 15, 02:00/);
});

it("shows a deleted record and its delete on the patient's clock", async () => {
  pageState.url = new URL(
    "http://localhost/reports/treatments?view=deleted"
  ) as typeof pageState.url;
  await render(TreatmentsPage);

  await expect
    .element(page.getByRole("listitem"))
    .toMatchTextContent(/Mar 15, 2026, 0?2:00.*Deleted Mar 15, 2026, 0?3:00/);
  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
});

it("stores a new record at the time typed, with the patient's offset", async () => {
  await render(TreatmentsPage);

  await page.getByRole("button", { name: "Add treatment" }).click();
  await page.getByRole("menuitem", { name: "Notes" }).click();
  await dialog().getByLabelText("Text").fill("Walk");
  await dialog().getByLabelText("Date & time").fill("2026-03-15T03:00");
  await dialog().getByRole("button", { name: "Create record" }).click();

  await expect.poll(() => remote.create.mock.calls.length).toBe(1);
  expect(remote.create.mock.calls[0][0].data).toMatchObject({
    timestamp: "2026-03-14T21:15:00.000Z",
    utcOffset: 345,
  });
});
