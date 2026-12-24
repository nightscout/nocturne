import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it, vi } from "vitest";

const { create, toastError } = vi.hoisted(() => ({ create: vi.fn(), toastError: vi.fn() }));
vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: toastError } }));
vi.mock("#lib/api/generated/reservoirReports.generated.remote.js", () => ({ create }));

import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import ReservoirReportDialog from "./ReservoirReportDialog.svelte";

it("repeats a report under its id after a lost answer, and gives the next report its own", async () => {
  create.mockRejectedValueOnce(new TypeError("Failed to fetch")).mockResolvedValue({});
  const { rerender } = await render(ReservoirReportDialog, { open: true });
  const record = page.getByRole("button", { name: "Record", exact: true });
  const report = async () => {
    await overlayFocused();
    await page.getByLabelText("Units").fill("85");
    await record.click();
  };

  await report();
  await vi.waitFor(() => expect(toastError).toHaveBeenCalled());
  await expect.element(record).toBeEnabled();
  await record.click();
  await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
  await rerender({ open: false });
  await rerender({ open: true });
  await report();

  await vi.waitFor(() => expect(create).toHaveBeenCalledTimes(3));
  const [lost, again, next] = create.mock.calls.map(([request]) => request);
  expect(lost).toMatchObject({ recordId: expect.any(String), isRepeat: false });
  expect(again).toMatchObject({ recordId: lost.recordId, isRepeat: true });
  expect(next.isRepeat).toBe(false);
  expect(next.recordId).not.toBe(lost.recordId);
});
