import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { TreatmentDeleter, TreatmentRecordKind, type DeletedTreatment } from "#lib/api/index.js";
import { deferredQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import type { LoggedRecord } from "#lib/components/entries/entry-deletion.svelte.js";

const getDeleted = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/treatmentLogs.generated.remote.js", () => ({ getDeleted }));
const restore = vi.hoisted(() =>
  vi.fn(async (_records: LoggedRecord[], _store: unknown): Promise<void> => {})
);
vi.mock("#lib/components/entries/entry-deletion.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/components/entries/entry-deletion.svelte.js")>()),
  restore,
}));

import DeletedRecords from "./DeletedRecords.svelte";

const at = Date.UTC(2026, 0, 5, 9, 0);
const deletedAt = "2026-01-06T10:00:00Z";
const records: DeletedTreatment[] = [
  {
    kind: TreatmentRecordKind.Carbs,
    id: "c-1",
    deletedAt,
    deletedBy: TreatmentDeleter.Person,
    deletedByName: "Owner",
    carbs: { id: "c-1", carbs: 45, mills: at },
  },
  {
    kind: TreatmentRecordKind.TempBasal,
    id: "t-1",
    deletedAt,
    deletedBy: TreatmentDeleter.App,
    tempBasal: { id: "t-1", rate: 0.5, startMills: at },
  },
  {
    kind: TreatmentRecordKind.Override,
    id: "o-1",
    deletedAt,
    deletedBy: TreatmentDeleter.Unknown,
    span: { id: "sent-id", givenName: "Jogging", startMills: at },
  },
  {
    kind: TreatmentRecordKind.TemporaryTarget,
    id: "g-1",
    deletedAt,
    deletedBy: TreatmentDeleter.Person,
    span: { id: "sent-target", givenName: "Eating soon", startMills: at },
  },
];

const row = (text: string) => page.getByRole("listitem").filter({ hasText: text });

describe("DeletedRecords", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    pageState.data = { effectivePermissions: ["treatments.readwrite"] };
    getDeleted.mockImplementation(() => remoteQuery(() => ({ records, hasMore: false })));
  });

  it("says what each record was and who deleted it", async () => {
    await render(DeletedRecords);

    await expect.element(row("Carbs")).toMatchTextContent(/45g.*by Owner/);
    await expect.element(row("Temp basals")).toMatchTextContent(/0\.50? U\/h.*by an app/);
    await expect.element(row("Overrides")).toMatchTextContent(/Jogging/);
    await expect.element(row("Overrides")).not.toMatchTextContent(/ by /);
    await expect.element(row("Temporary targets")).toMatchTextContent(/Eating soon.*by a person/);
  });

  it("restores the record of its row by the id the list gave", async () => {
    await render(DeletedRecords);

    await row("Temp basals").getByRole("button", { name: "Restore Temp basals, 0.50 U/h" }).click();
    await row("Overrides")
      .getByRole("button", { name: /Restore/ })
      .click();
    await row("Temporary targets")
      .getByRole("button", { name: /Restore/ })
      .click();
    await row("Carbs")
      .getByRole("button", { name: /Restore/ })
      .click();

    expect(restore.mock.calls.map(([restored]) => restored)).toEqual([
      [{ kind: "tempBasal", id: "t-1" }],
      [{ kind: "override", id: "o-1", amount: undefined }],
      [{ kind: "temporaryTarget", id: "g-1", amount: undefined }],
      [{ kind: "carbs", id: "c-1", amount: 45 }],
    ]);
  });

  it("asks for older deletes on request, and offers none when there are none", async () => {
    getDeleted.mockImplementation(({ limit }: { limit: number }) =>
      remoteQuery(() => ({ records, hasMore: limit < 100 }))
    );
    await render(DeletedRecords);
    const older = page.getByRole("button", { name: "Show older deletes" });

    await older.click();

    await expect.element(older).not.toBeInTheDocument();
    expect(getDeleted.mock.calls.at(-1)).toEqual([{ limit: 100, kind: undefined }]);
  });

  it("asks for one type, of those the viewer may restore", async () => {
    await render(DeletedRecords);

    await page.getByRole("button", { name: "Type of record" }).click();
    await expect.element(page.getByRole("option", { name: "Temp basals" })).toBeVisible();
    await expect.element(page.getByRole("option", { name: "BG checks" })).not.toBeInTheDocument();
    await page.getByRole("option", { name: "Temp basals" }).click();

    await expect
      .poll(() => getDeleted.mock.calls.at(-1))
      .toEqual([{ limit: 50, kind: TreatmentRecordKind.TempBasal }]);
  });

  it("asks for the first page again when the type changes", async () => {
    getDeleted.mockImplementation(() => remoteQuery(() => ({ records, hasMore: true })));
    await render(DeletedRecords);
    await page.getByRole("button", { name: "Show older deletes" }).click();
    await expect.poll(() => getDeleted.mock.calls.at(-1)?.[0].limit).toBe(100);

    await page.getByRole("button", { name: "Type of record" }).click();
    await page.getByRole("option", { name: "Carbs" }).click();

    await expect
      .poll(() => getDeleted.mock.calls.at(-1))
      .toEqual([{ limit: 50, kind: TreatmentRecordKind.Carbs }]);
  });

  it("keeps its rows while older deletes load, and when they cannot be read", async () => {
    const older = deferredQuery<{ records: DeletedTreatment[]; hasMore: boolean }>();
    getDeleted.mockImplementation(({ limit }: { limit: number }) =>
      limit > 50 ? older.query : remoteQuery(() => ({ records, hasMore: true }))
    );
    const { unmount } = await render(DeletedRecords);
    await page.getByRole("button", { name: "Show older deletes" }).click();
    await expect.element(page.getByRole("button", { name: "Show older deletes" })).toBeDisabled();
    await expect.element(row("Carbs")).toBeVisible();
    await unmount();

    getDeleted.mockImplementation(({ limit }: { limit: number }) =>
      limit > 50
        ? remoteQueryError({ status: 500 })
        : remoteQuery(() => ({ records, hasMore: true }))
    );
    await render(DeletedRecords);
    await page.getByRole("button", { name: "Show older deletes" }).click();
    await expect.element(page.getByText("Could not load the deleted records.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Try again" })).toBeVisible();
    await expect.element(row("Carbs")).toBeVisible();
  });

  it("drops a record from the list once the list is read again after its restore", async () => {
    let stored = $state.raw(records);
    getDeleted.mockImplementation(() => remoteQuery(() => ({ records: stored, hasMore: false })));
    restore.mockImplementationOnce(async ([restored]) => {
      stored = stored.filter((record) => record.id !== restored.id);
    });
    await render(DeletedRecords);

    await row("Carbs")
      .getByRole("button", { name: /Restore/ })
      .click();

    await expect.element(row("Carbs")).not.toBeInTheDocument();
    await expect.element(row("Temp basals")).toBeVisible();
  });

  it("says when there are none, and when they could not be read", async () => {
    getDeleted.mockImplementation(() => remoteQuery(() => ({ records: [], hasMore: false })));
    const { unmount } = await render(DeletedRecords);
    await expect.element(page.getByText("No deleted records.")).toBeVisible();
    await unmount();

    getDeleted.mockImplementation(() => remoteQueryError({ status: 500 }));
    await render(DeletedRecords);
    await expect.element(page.getByText("Could not load the deleted records.")).toBeVisible();
  });
});
