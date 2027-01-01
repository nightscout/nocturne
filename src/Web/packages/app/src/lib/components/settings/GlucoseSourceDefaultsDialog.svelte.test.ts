import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { dragOver, startDrag } from "#lib/test-utils/drag.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import { describe, expect, it, vi } from "vitest";
import { GlucoseProcessing, type GlucoseProcessingSourceDefault } from "#lib/api/index.js";
import GlucoseSourceDefaultsDialog from "./GlucoseSourceDefaultsDialog.svelte";

const stored = (): GlucoseProcessingSourceDefault[] => [
  { match: "xDrip", field: "device", processing: GlucoseProcessing.Smoothed },
];

describe("GlucoseSourceDefaultsDialog", () => {
  it("keeps the rules being edited when the stored rules are read again", async () => {
    const view = await render(GlucoseSourceDefaultsDialog, {
      open: true,
      rules: stored(),
      onSave: vi.fn(),
      onCancel: vi.fn(),
    });
    await expect.element(page.getByPlaceholder("Prefix to match...")).toBeVisible();

    await page.getByRole("button", { name: /add rule/i }).click();
    expect(page.getByPlaceholder("Prefix to match...").elements()).toHaveLength(2);

    await view.rerender({ rules: stored() });

    expect(page.getByPlaceholder("Prefix to match...").elements()).toHaveLength(2);
  });

  it("cannot save until each rule has a prefix", async () => {
    const onSave = vi.fn();
    await render(GlucoseSourceDefaultsDialog, {
      open: true,
      rules: stored(),
      onSave,
      onCancel: vi.fn(),
    });
    const save = page.getByRole("button", { name: "Save" });
    await expect.element(save).toBeEnabled();

    await page.getByRole("button", { name: /add rule/i }).click();
    await expect.element(save).toBeDisabled();
    await expect.element(page.getByText("Enter a prefix for each rule.")).toBeVisible();

    await page.getByPlaceholder("Prefix to match...").nth(1).fill("Loop");
    await save.click();
    expect(onSave).toHaveBeenCalledWith([
      ...stored(),
      { match: "Loop", field: "device", processing: GlucoseProcessing.Smoothed },
    ]);
  });

  it("removes the rule that its button names", async () => {
    await render(GlucoseSourceDefaultsDialog, {
      open: true,
      rules: [...stored(), { ...stored()[0], match: "Loop" }],
      onSave: vi.fn(),
      onCancel: vi.fn(),
    });

    await page.getByRole("button", { name: "Remove rule 1" }).click();

    await expect.element(page.getByPlaceholder("Prefix to match...")).toHaveValue("Loop");
  });

  it("marks the rule a dragged one lands on, with forced colors", async () => {
    await render(GlucoseSourceDefaultsDialog, {
      open: true,
      rules: [...stored(), { ...stored()[0], match: "Loop" }],
      onSave: vi.fn(),
      onCancel: vi.fn(),
    });
    await expect.element(page.getByRole("listitem").first()).toBeVisible();
    const [first, second] = page.getByRole("listitem").elements();

    await startDrag(first);
    expect(await markedBy(second, () => dragOver(second))).toBeGreaterThan(1);
  });
});
