import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import AddElementMenu from "./AddElementMenu.svelte";

describe("AddElementMenu", () => {
  it("names each group and each element it offers", async () => {
    await render(AddElementMenu, {
      position: "top",
      open: true,
      parts: undefined,
      chartOptionsReady: true,
      chartOptionsFailed: false,
      onOpenChange: vi.fn(),
      onAddElement: vi.fn(),
    });

    for (const group of ["Glucose", "Loop", "Trackers", "Display"]) {
      await expect.element(page.getByText(group, { exact: true }).first()).toBeVisible();
    }
    for (const element of [
      "Glucose",
      "Change",
      "Insulin on board",
      "Carbs on board",
      "Time",
      "Glucose chart",
    ]) {
      await expect.element(page.getByRole("button", { name: element, exact: true })).toBeVisible();
    }
  });
});
