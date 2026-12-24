import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { ConnectorUnreadRecordsDto } from "@nocturne/api-client";

const dismissUnread = vi.hoisted(() =>
  vi.fn((_args: unknown): Promise<unknown> => Promise.resolve())
);
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({ dismissUnread }));
const toastError = vi.hoisted(() => vi.fn());
vi.mock("svelte-sonner", () => ({ toast: { error: toastError } }));

import UnreadRecordsNote from "./UnreadRecordsNote.svelte";

const unread: ConnectorUnreadRecordsDto = {
  records: 3,
  doses: 2,
  newestDoseAt: "2026-09-01T08:00:00Z",
  basalPrograms: [{ name: "Day", keepsEarlierVersion: true, isActive: true }],
  through: "2026-09-01T09:00:00Z",
};

describe("UnreadRecordsNote", () => {
  beforeEach(() => {
    dismissUnread.mockReset().mockResolvedValue(undefined);
    toastError.mockReset();
  });

  it("says what is left out, and when the newest dose was", async () => {
    await render(UnreadRecordsNote, { connectorId: "glooko", unread, canDismiss: false });

    await expect.element(page.getByText(/^3 records were not added/)).toBeVisible();
    await expect.element(page.getByText(/^2 doses were not added/)).toBeVisible();
    await expect.element(page.getByText(/active basal program "Day"/)).toBeVisible();
    await expect.element(page.getByText("Newest dose left out")).toBeVisible();
    expect(page.getByRole("button", { name: "Dismiss" }).elements()).toHaveLength(0);
  });

  it("dismisses the note as it was read", async () => {
    await render(UnreadRecordsNote, { connectorId: "glooko", unread, canDismiss: true });

    await page.getByRole("button", { name: "Dismiss" }).click();

    expect(dismissUnread).toHaveBeenCalledWith({
      connectorId: "glooko",
      request: { through: unread.through },
    });
  });

  it("says so when the note could not be dismissed", async () => {
    dismissUnread.mockRejectedValue(new Error("down"));
    await render(UnreadRecordsNote, { connectorId: "glooko", unread, canDismiss: true });

    await page.getByRole("button", { name: "Dismiss" }).click();

    await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
    await expect.element(page.getByRole("button", { name: "Dismiss" })).toBeEnabled();
  });
});
