import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import ProfileCreateDialog from "./ProfileCreateDialog.svelte";

function renderDialog() {
  const onSave = vi.fn();
  render(ProfileCreateDialog, {
    props: { open: true, onClose: vi.fn(), onSave },
  });
  return onSave;
}

describe("ProfileCreateDialog duration of insulin action", () => {
  it("starts empty and saves none", async () => {
    const onSave = renderDialog();

    await expect.element(page.getByLabelText("DIA (hours)")).toHaveValue(null);
    await page.getByLabelText("Profile name *").fill("Weekday");
    await page.getByRole("button", { name: "Create profile" }).click();

    expect(onSave).toHaveBeenCalledOnce();
    expect(onSave.mock.calls[0][0].dia).toBeNull();
  });

  it("saves the value the person types", async () => {
    const onSave = renderDialog();

    await page.getByLabelText("Profile name *").fill("Weekday");
    await page.getByLabelText("DIA (hours)").fill("5");
    await page.getByRole("button", { name: "Create profile" }).click();

    expect(onSave.mock.calls[0][0].dia).toBe(5);
  });
});
