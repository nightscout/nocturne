import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const surfaceWatch = vi.hoisted(() => ({
  onchange: undefined as ((surface: "light" | "dark") => void) | undefined,
}));
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: (onchange: (surface: "light" | "dark") => void) => {
    surfaceWatch.onchange = onchange;
    return () => {};
  },
  getPresentation: () => "animated",
  WARM_IDLE_TIMEOUT_MS: 0,
  getEngineHost: () => ({ ready: true, booting: null }),
}));

import { fakePlayer } from "#lib/test-stubs/Artwork.test-stub.svelte";
import StepArtwork from "./StepArtwork.svelte";

const artwork = () => page.getByTestId("artwork");

describe("StepArtwork", () => {
  beforeEach(() => {
    fakePlayer.seeks = [];
    fakePlayer.state.mode = "live";
    fakePlayer.state.motion = "full";
  });

  it("plays a step's artwork once on its own", async () => {
    await render(StepArtwork, { art: "source" });

    await expect.element(artwork()).toHaveAttribute("data-artwork", "plug");
    await expect.element(artwork()).toHaveAttribute("data-autoplay", "once");
    expect(fakePlayer.seeks).toEqual([]);
  });

  it("reveals the import artwork as far as the import has got", async () => {
    const view = await render(StepArtwork, { art: "import", progress: 0.25 });

    await expect.element(artwork()).toHaveAttribute("data-autoplay", "never");
    await expect.poll(() => fakePlayer.seeks.at(-1)).toBe(0.25);

    await view.rerender({ art: "import", progress: 0.504 });
    await expect.poll(() => fakePlayer.seeks.at(-1)).toBe(0.504);
  });

  // Reduced motion shows the finished artwork; rewinding it to the import's
  // progress would animate it after all.
  it("leaves a reduced-motion artwork finished", async () => {
    fakePlayer.state.motion = "reduced";

    await render(StepArtwork, { art: "import", progress: 0.4 });

    await expect.element(artwork()).toBeInTheDocument();
    expect(fakePlayer.seeks).toEqual([]);
  });

  it("follows the import once the still drawn while the engine was cold goes live", async () => {
    Object.assign(fakePlayer.state, { mode: "static", motion: "reduced" });
    await render(StepArtwork, { art: "import", progress: 0.4 });
    await expect.element(artwork()).toBeInTheDocument();
    expect(fakePlayer.seeks).toEqual([]);

    fakePlayer.goLive();

    await expect.poll(() => fakePlayer.seeks.at(-1)).toBe(0.4);
  });
});

describe("StepArtwork theme", () => {
  afterEach(() => {
    delete document.documentElement.dataset.hydrated;
  });

  it("hands the artwork the new surface when the theme changes", async () => {
    // Mounted on the client, after the page's hydration.
    document.documentElement.dataset.hydrated = "";
    await render(StepArtwork, { art: "welcome" });
    await expect.element(artwork()).toHaveAttribute("data-surface", "light");

    surfaceWatch.onchange?.("dark");

    await expect.element(artwork()).toHaveAttribute("data-surface", "dark");
  });

  it("names no surface while it hydrates the server's pair of stills, then the one a theme change brings", async () => {
    await render(StepArtwork, { art: "welcome" });
    await expect.element(artwork()).toBeInTheDocument();
    expect(artwork().element().hasAttribute("data-surface")).toBe(false);

    surfaceWatch.onchange?.("dark");

    await expect.element(artwork()).toHaveAttribute("data-surface", "dark");
  });
});
