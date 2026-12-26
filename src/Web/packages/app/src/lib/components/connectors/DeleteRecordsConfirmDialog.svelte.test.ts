import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import type { DataSourceDeleteResult } from "@nocturne/api-client";

const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock("svelte-sonner", () => ({ toast }));

import DeleteRecordsConfirmDialog from "./DeleteRecordsConfirmDialog.svelte";

const refusal = { status: 409, body: { message: "A job still runs on this data." } };

function held() {
  let settle!: {
    resolve: (result: DataSourceDeleteResult) => void;
    reject: (error: unknown) => void;
  };
  const promise = new Promise<DataSourceDeleteResult>((resolve, reject) => {
    settle = { resolve, reject };
  });
  return { onDelete: vi.fn(() => promise), ...settle };
}

const props = (over: Record<string, unknown> = {}) => ({
  open: true,
  name: "Glooko",
  recordCounts: [],
  windowDays: 30,
  onDelete: vi.fn(),
  ...over,
});

const confirm = page.getByRole("button", { name: "Delete all data" });

async function startDelete() {
  await page.getByRole("textbox").fill("DELETE");
  await confirm.click();
}

describe("DeleteRecordsConfirmDialog", () => {
  beforeEach(() => {
    toast.success.mockClear();
    toast.error.mockClear();
  });

  it("says that the food list and the carb entries stay when food records are deleted", async () => {
    await render(DeleteRecordsConfirmDialog, props({ recordCounts: [["Food", 3]] }));

    await expect
      .element(page.getByText(/Your food list keeps the foods from Glooko/))
      .toBeVisible();
  });

  it("does not speak of food when no food record is deleted", async () => {
    await render(DeleteRecordsConfirmDialog, props({ recordCounts: [["Glucose", 3]] }));

    await expect.element(confirm).toBeVisible();
    expect(page.getByText(/food/).elements()).toHaveLength(0);
  });

  it("sends one delete while the first one runs", async () => {
    const run = held();
    await render(DeleteRecordsConfirmDialog, props({ onDelete: run.onDelete }));

    await startDelete();

    await expect.element(confirm).toBeDisabled();
    expect(run.onDelete).toHaveBeenCalledOnce();
  });

  it("shows a refusal in the dialog it was started from", async () => {
    const run = held();
    await render(DeleteRecordsConfirmDialog, props({ onDelete: run.onDelete }));
    await startDelete();

    run.reject(refusal);

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("A job still runs on this data.");
    expect(toast.error).not.toHaveBeenCalled();
  });

  it("does not show the refusal of one source in the dialog of the next", async () => {
    const run = held();
    const first = props({ onDelete: run.onDelete });
    const screen = await render(DeleteRecordsConfirmDialog, first);
    await startDelete();
    await screen.rerender({ ...first, open: false });
    await screen.rerender({ ...first, open: true, name: "Tidepool" });

    run.reject(refusal);

    await expect
      .poll(() => toast.error.mock.calls)
      .toEqual([
        ["Failed to delete data: Glooko", { description: "A job still runs on this data." }],
      ]);
    await expect.element(page.getByRole("alertdialog")).toMatchTextContent("Tidepool");
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
  });

  it("names the source it deleted, and leaves the dialog of the next one open", async () => {
    const run = held();
    const onDeleted = vi.fn();
    const first = props({ onDelete: run.onDelete, onDeleted });
    const screen = await render(DeleteRecordsConfirmDialog, first);
    await startDelete();
    await screen.rerender({ ...first, open: false });
    await screen.rerender({ ...first, open: true, name: "Tidepool" });

    run.resolve({ success: true, totalDeleted: 3 });

    await expect.poll(() => toast.success.mock.calls).toEqual([["Deleted 3 records from Glooko"]]);
    expect(onDeleted).toHaveBeenCalledExactlyOnceWith(false);
    // A dialog that is closing stays in the page for its animation.
    await expect.element(page.getByRole("alertdialog")).toHaveAttribute("data-state", "open");
    await expect.element(page.getByRole("alertdialog")).toMatchTextContent("Tidepool");
  });
});
