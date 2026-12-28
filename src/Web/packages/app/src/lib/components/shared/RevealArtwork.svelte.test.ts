import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => (resolve = r));
  return { promise, resolve };
}

const engine = vi.hoisted(() => ({
  presentation: "animated" as "animated" | "still" | "off",
  wanted: true,
  ready: false,
  booting: null as Promise<void> | null,
  warms: 0,
  warm: undefined as { promise: Promise<boolean>; resolve: (value: boolean) => void } | undefined,
  notBooting: undefined as { promise: Promise<void>; resolve: () => void } | undefined,
}));

vi.mock("#lib/stores/illustrations.svelte.js", () => ({
  watercolourWanted: () => engine.wanted,
}));

vi.mock("#lib/utils/when-idle.js", () => import("#lib/test-stubs/when-idle.js"));

vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: (await import("#lib/test-stubs/reduced-motion.svelte.js"))
    .prefersReducedMotion,
}));

vi.mock("water-ui", async () => ({
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  getPresentation: () => engine.presentation,
  WARM_IDLE_TIMEOUT_MS: 0,
  getEngineHost: () => ({
    get ready() {
      return engine.ready;
    },
    get booting() {
      return engine.booting;
    },
    warm: () => {
      engine.warms += 1;
      return engine.warm!.promise;
    },
    whenNotBooting: () => engine.notBooting?.promise ?? Promise.resolve(),
  }),
}));

import RevealArtwork from "./RevealArtwork.svelte";
import { motion } from "#lib/test-stubs/reduced-motion.svelte.js";
import { flushIdle, resetIdle } from "#lib/test-stubs/when-idle.js";

const artwork = () => page.getByTestId("artwork");
const mounted = () => document.querySelector("[data-testid=artwork]") !== null;
const warmed = () =>
  expect
    .poll(() => {
      flushIdle();
      return engine.warms;
    })
    .toBe(1);

function resetEngine() {
  Object.assign(engine, {
    presentation: "animated",
    wanted: true,
    ready: false,
    booting: null,
    warms: 0,
    warm: deferred<boolean>(),
    notBooting: undefined,
  });
  motion.reduced = false;
  resetIdle();
}

describe("RevealArtwork mounted on the client", () => {
  beforeEach(() => {
    resetEngine();
    // The root layout's mark that the page's hydration is over.
    document.documentElement.dataset.hydrated = "";
  });

  it("holds the warm back until the page is idle", async () => {
    await render(RevealArtwork, { artwork: "plug" });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(engine.warms).toBe(0);

    flushIdle();

    expect(engine.warms).toBe(1);
  });

  it("drops the wait for idle when it unmounts first", async () => {
    const view = await render(RevealArtwork, { artwork: "plug" });
    await new Promise((resolve) => setTimeout(resolve, 50));

    view.unmount();
    flushIdle();

    expect(engine.warms).toBe(0);
  });

  it("holds its slot while the engine warms, then mounts the artwork", async () => {
    const view = await render(RevealArtwork, { artwork: "plug", class: "size-56" });

    await warmed();
    expect(mounted()).toBe(false);
    expect(view.container.querySelector("div.size-56")).not.toBeNull();

    engine.ready = true;
    engine.warm!.resolve(true);

    await expect.element(artwork()).toHaveAttribute("data-artwork", "plug");
  });

  it("waits for a boot still clearing after the warm resolves", async () => {
    engine.notBooting = deferred();
    await render(RevealArtwork, { artwork: "plug" });
    await warmed();

    engine.warm!.resolve(true);
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(mounted()).toBe(false);

    engine.notBooting.resolve();
    await expect.element(artwork()).toBeInTheDocument();
  });

  it("mounts the artwork when there is no GPU to warm", async () => {
    await render(RevealArtwork, { artwork: "plug" });
    await warmed();

    engine.warm!.resolve(false);

    await expect.element(artwork()).toBeInTheDocument();
  });

  it("mounts at once when the engine is already up", async () => {
    engine.ready = true;

    await render(RevealArtwork, { artwork: "plug" });

    await expect.element(artwork()).toBeInTheDocument();
    expect(engine.warms).toBe(0);
  });

  it("warms rather than mount against a boot in progress", async () => {
    engine.ready = true;
    engine.booting = new Promise(() => {});

    await render(RevealArtwork, { artwork: "plug" });

    await warmed();
    expect(mounted()).toBe(false);
  });

  it("drops a warm that settles after it unmounts", async () => {
    const view = await render(RevealArtwork, { artwork: "plug" });
    await warmed();

    view.unmount();
    engine.warm!.resolve(true);
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(mounted()).toBe(false);
  });

  it.each([
    ["under still", () => (engine.presentation = "still")],
    ["under off", () => (engine.presentation = "off")],
    ["when the browser saves data", () => (engine.wanted = false)],
    ["under reduced motion", () => (motion.reduced = true)],
  ])("mounts at once %s, booting nothing", async (_, arrange) => {
    arrange();

    await render(RevealArtwork, { artwork: "plug" });

    await expect.element(artwork()).toBeInTheDocument();
    expect(engine.warms).toBe(0);
  });

  it("mounts without warming when reduced motion is asked for while the engine warms", async () => {
    await render(RevealArtwork, { artwork: "plug" });
    await warmed();
    expect(mounted()).toBe(false);

    motion.reduced = true;

    await expect.element(artwork()).toBeInTheDocument();
  });

  it("mounts at once for a mode the engine does not decide", async () => {
    await render(RevealArtwork, { artwork: "plug", mode: "baked" });

    await expect.element(artwork()).toHaveAttribute("data-mode", "baked");
    expect(engine.warms).toBe(0);
  });

  it("warms under reduced motion when the artwork plays in full regardless", async () => {
    motion.reduced = true;

    await render(RevealArtwork, { artwork: "plug", motion: "full" });

    await warmed();
    expect(mounted()).toBe(false);
  });
});

describe("RevealArtwork hydrating a server-rendered page", () => {
  beforeEach(() => {
    resetEngine();
    delete document.documentElement.dataset.hydrated;
  });

  it("is the artwork from the start, so the still the server painted is kept", async () => {
    await render(RevealArtwork, { artwork: "plug", class: "size-56" });

    expect(mounted()).toBe(true);
    await expect.element(artwork()).toHaveAttribute("data-artwork", "plug");
    expect(engine.warms).toBe(0);
  });

  it("warms the engine once the page is idle, for a player its host drives", async () => {
    await render(RevealArtwork, { artwork: "plug", autoplay: "never" });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(engine.warms).toBe(0);

    await warmed();

    expect(mounted()).toBe(true);
  });

  it("keeps the artwork mounted when the warm settles", async () => {
    await render(RevealArtwork, { artwork: "plug" });
    const first = artwork().element();
    await warmed();

    engine.ready = true;
    engine.warm!.resolve(true);
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(artwork().element()).toBe(first);
    expect(engine.warms).toBe(1);
  });

  it("does not warm an engine that is already up", async () => {
    engine.ready = true;

    await render(RevealArtwork, { artwork: "plug" });
    flushIdle();
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(mounted()).toBe(true);
    expect(engine.warms).toBe(0);
  });

  it.each([
    ["under still", () => (engine.presentation = "still")],
    ["under off", () => (engine.presentation = "off")],
    ["when the browser saves data", () => (engine.wanted = false)],
    ["under reduced motion", () => (motion.reduced = true)],
  ])("boots nothing %s", async (_, arrange) => {
    arrange();

    await render(RevealArtwork, { artwork: "plug" });
    flushIdle();
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(mounted()).toBe(true);
    expect(engine.warms).toBe(0);
  });

  it("drops the wait for idle when it unmounts first", async () => {
    const view = await render(RevealArtwork, { artwork: "plug" });
    await new Promise((resolve) => setTimeout(resolve, 50));

    view.unmount();
    flushIdle();

    expect(engine.warms).toBe(0);
  });
});
