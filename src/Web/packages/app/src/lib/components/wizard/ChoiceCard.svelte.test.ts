import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  DropSurface: (await import("#lib/test-stubs/DropSurface.test-stub.svelte")).default,
}));

import ChoiceCard from "./ChoiceCardHarness.test.svelte";

describe("ChoiceCard", () => {
  it("is the radio itself, and holds the wash on the chosen card only", async () => {
    render(ChoiceCard);

    const fresh = page.getByRole("radio", { name: "Start with a blank slate" });
    const migration = page.getByRole("radio", { name: "Migrate Nightscout data" });
    await expect.element(fresh).toHaveAttribute("aria-checked", "true");
    await expect.element(fresh).toHaveAttribute("data-mark-shown", "true");
    await expect.element(migration).not.toHaveAttribute("data-mark-shown");

    await migration.click();

    await expect.element(migration).toHaveAttribute("aria-checked", "true");
    await expect.element(migration).toHaveAttribute("data-mark-shown", "true");
    await expect.element(fresh).not.toHaveAttribute("data-mark-shown");
  });

  it("fills the chosen card's dot", async () => {
    render(ChoiceCard);

    const dot = (name: string) =>
      page.getByRole("radio", { name }).element().querySelector("[data-choice-dot]")!;
    await expect
      .element(page.getByRole("radio", { name: "Start with a blank slate" }))
      .toBeVisible();
    expect(dot("Start with a blank slate").className).toContain("bg-primary");
    expect(dot("Migrate Nightscout data").className).not.toContain("bg-primary");
  });
});
