import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { illustrations } from "#lib/stores/illustrations.svelte.js";

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
}));

import ChoiceCard from "./ChoiceCardHarness.test.svelte";

const card = (name: string) => page.getByRole("radio", { name });

describe("ChoiceCard", () => {
  afterEach(() => {
    illustrations.current = "animated";
    delete document.documentElement.dataset.hydrated;
  });

  it("renders the chosen card's wash with the card, marked as watercolour a browser saving data does not fetch", async () => {
    await render(ChoiceCard);

    const wash = document.querySelector("[data-choice-wash] [data-testid=artwork]");
    expect(wash).not.toBeNull();
    expect(wash!.classList.contains("watercolour-incidental")).toBe(true);
  });

  it("leaves the wash out with illustrations off", async () => {
    illustrations.current = "off";
    document.documentElement.dataset.hydrated = "";

    await render(ChoiceCard);

    await expect.element(card("Start with a blank slate")).toHaveAttribute("aria-checked", "true");
    expect(document.querySelector("[data-choice-wash]")).toBeNull();
  });

  it("fills the chosen card with the wash, and moves it with the choice", async () => {
    await render(ChoiceCard);

    const fresh = card("Start with a blank slate");
    const migration = card("Migrate Nightscout data");
    await expect.element(fresh).toHaveAttribute("aria-checked", "true");
    await expect.element(fresh.getByTestId("artwork")).toHaveAttribute("data-artwork", "wash");
    expect(migration.getByTestId("artwork").query()).toBeNull();

    await migration.click();

    await expect.element(migration).toHaveAttribute("aria-checked", "true");
    await expect.element(migration.getByTestId("artwork")).toBeInTheDocument();
    expect(fresh.getByTestId("artwork").query()).toBeNull();
  });

  it("sets the chosen card's muted copy in the foreground, which holds its contrast on the wash", async () => {
    await render(ChoiceCard);

    const muted = (name: string) =>
      getComputedStyle(card(name).element().querySelector(".text-muted-foreground")!).color;
    const foreground = getComputedStyle(document.documentElement).getPropertyValue("--foreground");
    await expect.element(card("Start with a blank slate")).toBeVisible();

    const probe = document.createElement("span");
    probe.style.color = foreground;
    document.body.append(probe);
    const foregroundColour = getComputedStyle(probe).color;
    probe.remove();

    expect(muted("Start with a blank slate")).toBe(foregroundColour);
    expect(muted("Migrate Nightscout data")).not.toBe(foregroundColour);
  });

  it("fills the chosen card's dot", async () => {
    await render(ChoiceCard);

    const dot = (name: string) => card(name).element().querySelector("[data-choice-dot]")!;
    await expect.element(card("Start with a blank slate")).toBeVisible();
    expect(dot("Start with a blank slate").className).toContain("bg-primary");
    expect(dot("Migrate Nightscout data").className).not.toContain("bg-primary");
  });
});
