import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import RuleBuilderAddPicker from "./RuleBuilderAddPicker.svelte";

const { innerWidth, innerHeight } = window;
afterEach(() => page.viewport(innerWidth, innerHeight));

describe("the menu that adds a condition", () => {
  it("fits a phone on its side, and scrolls to its last item", async () => {
    await page.viewport(700, 300);
    await render(RuleBuilderAddPicker, { onAddLeaf: vi.fn(), onAddGroup: vi.fn() });
    await page.getByTestId("alert-add-condition").click();

    const menu = page.getByTestId("alert-add-picker").element();
    const last = page.getByRole("menuitem").elements().at(-1)!;
    last.scrollIntoView({ block: "end" });

    await vi.waitFor(() => {
      const box = menu.getBoundingClientRect();
      expect(box.top).toBeGreaterThanOrEqual(0);
      expect(box.bottom).toBeLessThanOrEqual(window.innerHeight);
      expect(last.getBoundingClientRect().bottom).toBeLessThanOrEqual(box.bottom);
    });
  });
});
