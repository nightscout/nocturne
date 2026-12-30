import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DARK_ONLY_COLOR_THEMES, THEME_ROOT_CLASS } from "#lib/stores/appearance-store.svelte.js";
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

  it("keeps the chosen card's copy above the wash", async () => {
    await render(ChoiceCard);

    const copy = card("Start with a blank slate").element().lastElementChild!;
    expect(copy.textContent).toContain("Start with a blank slate");
    expect(getComputedStyle(copy).position).toBe("relative");
    expect(
      document.querySelector("[data-choice-wash]")!.compareDocumentPosition(copy) &
        Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();
  });

  it("fills the chosen card's dot", async () => {
    await render(ChoiceCard);

    const dot = (name: string) => card(name).element().querySelector("[data-choice-dot]")!;
    await expect.element(card("Start with a blank slate")).toBeVisible();
    expect(dot("Start with a blank slate").className).toContain("bg-primary");
    expect(dot("Migrate Nightscout data").className).not.toContain("bg-primary");
  });

  it.each([
    { theme: "a light", classes: "light", opacity: "0.45" },
    { theme: "a dark", classes: "dark", opacity: "0.3" },
    // With a light scheme stored, these carry no `dark`.
    ...DARK_ONLY_COLOR_THEMES.map((theme) => ({
      theme: `the ${theme}`,
      classes: THEME_ROOT_CLASS[theme]!,
      opacity: "0.3",
    })),
  ])("draws the wash at $opacity in $theme theme", async ({ classes, opacity }) => {
    const root = document.documentElement;
    const before = root.className;
    root.className = classes;
    try {
      await render(ChoiceCard);
      const wash = document.querySelector("[data-choice-wash]")!;
      expect(getComputedStyle(wash).opacity).toBe(opacity);
    } finally {
      root.className = before;
    }
  });

  it("leaves how the wash is drawn to the library, and shows it at once", async () => {
    await render(ChoiceCard);

    const wash = document.querySelector("[data-choice-wash]")!;
    expect(wash.querySelector("[data-testid=artwork]")!.hasAttribute("data-mode")).toBe(false);
    expect(getComputedStyle(wash).animationName).toBe("none");
  });

  describe("with the fixed picture", () => {
    const wash = () => document.querySelector("[data-choice-wash]")!;
    const reduceMotion = (value: "reduce" | "") =>
      cdp().send("Emulation.setEmulatedMedia", {
        features: [{ name: "prefers-reduced-motion", value }],
      });

    afterEach(() => reduceMotion(""));

    it("draws no other, and fades it in from nothing when the card is chosen", async () => {
      await render(ChoiceCard, { stillWash: true });
      await card("Migrate Nightscout data").click();

      const [fade] = wash().getAnimations();
      expect(wash().querySelector("[data-testid=artwork]")!.getAttribute("data-mode")).toBe(
        "static"
      );
      const { animationDuration } = getComputedStyle(wash());
      expect(animationDuration).toBe("0.3s");
      fade.pause();
      fade.currentTime = 0;
      expect(getComputedStyle(wash()).opacity).toBe("0");
    });

    it("does not fade it with reduced motion", async () => {
      await reduceMotion("reduce");
      await render(ChoiceCard, { stillWash: true });
      await card("Migrate Nightscout data").click();

      expect(wash().getAnimations()).toEqual([]);
      expect(Number(getComputedStyle(wash()).opacity)).toBeGreaterThan(0);
    });
  });
});
