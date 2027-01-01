import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";

const deleteDemoData = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({ deleteDemoData }));

import DemoDataSection from "./DemoDataSection.svelte";

describe("DemoDataSection", () => {
  beforeEach(async () => {
    deleteDemoData.mockReset().mockResolvedValue({ success: true, totalDeleted: 5 });
    pageState.data = { effectivePermissions: ["tenant.settings"] };
    await render(DemoDataSection, { open: true });
    await page.getByRole("button", { name: "Delete demo data" }).click();
  });

  const confirm = page.getByRole("alertdialog").getByRole("button", { name: "Delete demo data" });

  it.each([
    [1, "Deleted 1 record"],
    [5, "Deleted 5 records"],
  ])("says that it deleted %i", async (totalDeleted, text) => {
    deleteDemoData.mockResolvedValue({ success: true, totalDeleted });
    await page.getByRole("textbox").fill("DELETE");
    await confirm.click();

    await expect.element(page.getByText(text, { exact: true })).toBeVisible();
  });

  it("deletes only after the word is typed", async () => {
    await expect.element(confirm).toBeDisabled();
    await page.getByRole("textbox").fill("DELETE");
    expect(deleteDemoData).not.toHaveBeenCalled();
    await confirm.click();

    await expect.element(page.getByText("Demo data deleted")).toBeVisible();
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(deleteDemoData).toHaveBeenCalledOnce();
  });

  it("says in the dialog why the delete was refused", async () => {
    deleteDemoData.mockRejectedValue({ status: 409, body: { message: "The demo still runs." } });
    await page.getByRole("textbox").fill("DELETE");
    await confirm.click();

    await expect
      .element(page.getByRole("alertdialog").getByRole("alert"))
      .toMatchTextContent("The demo still runs.");
  });
});
