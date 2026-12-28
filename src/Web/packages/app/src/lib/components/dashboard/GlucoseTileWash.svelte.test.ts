import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { engine } from "#lib/test-stubs/Watercolour.test-stub.svelte";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import {
  releaseWatercolour,
  resetWatercolour,
} from "#lib/test-stubs/watercolour-deferral.svelte.js";
import GlucoseTileWashHarness from "./GlucoseTileWashHarness.test.svelte";

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

vi.mock("water-ui", async (importOriginal) => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return {
    ...(await importOriginal<typeof import("water-ui")>()),
    Artwork: fake.default,
    mountPlayer: fake.mountPlayer,
    bloomScene: fake.bloomScene,
  };
});

const FIVE_MINUTES_MS = 5 * 60_000;
// The wash keeps its last reading across mounts, so each test paints readings of its own.
let nextMills = 1_700_000_000_000;
const newReading = () => (nextMills += FIVE_MINUTES_MS);

const bloom = () => page.getByTestId("glucose-tile-bloom");
const greyWash = () => page.getByTestId("artwork-wash");
const priorFill = () => page.getByTestId("glucose-tile-prior-fill");

function paintBloom(progress: number) {
  for (const painting of engine.live()) if (painting.scene) painting.paint(progress);
}

/** A tile that has shown the loading skeleton and then a settled reading in `variant`. */
async function settledTile(variant: "high" | "low") {
  const view = await render(GlucoseTileWashHarness, {
    mills: undefined,
    variant: "neutral",
    isLoading: true,
  });
  await view.rerender({ mills: newReading(), variant, isLoading: false });
  await expect.element(bloom()).toBeInTheDocument();
  paintBloom(0.7);
  return view;
}

beforeEach(() => {
  releaseWatercolour();
});

afterEach(() => {
  illustrations.current = "animated";
});

describe("GlucoseTileWash", () => {
  it("blooms the first reading over the loading skeleton", async () => {
    const view = await render(GlucoseTileWashHarness, {
      mills: undefined,
      variant: "neutral",
      isLoading: true,
    });

    await view.rerender({ mills: newReading(), variant: "high", isLoading: false });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-accent");
    await expect.element(greyWash()).not.toBeInTheDocument();
  });

  it("plays no bloom for the reading on screen when the wash arrives, and blooms the next", async () => {
    const view = await render(GlucoseTileWashHarness, {
      mills: undefined,
      variant: "neutral",
      isLoading: true,
      washLoaded: false,
    });
    await view.rerender({ mills: newReading(), variant: "high", isLoading: false });

    await view.rerender({ washLoaded: true });

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
    await expect.element(priorFill()).not.toBeInTheDocument();

    await view.rerender({ mills: newReading(), variant: "low" });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-glucose-high");
  });

  it("takes the grey wash for a range change inside the first-interaction window, and blooms after it", async () => {
    resetWatercolour();
    const view = await render(GlucoseTileWashHarness, {
      mills: undefined,
      variant: "neutral",
      isLoading: true,
    });
    await view.rerender({ mills: newReading(), variant: "high", isLoading: false });
    await expect.element(greyWash()).toBeInTheDocument();
    await view.rerender({ mills: newReading(), variant: "low" });

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
    await expect.element(priorFill()).not.toBeInTheDocument();

    releaseWatercolour();
    await expect.element(bloom()).not.toBeInTheDocument();
    await view.rerender({ mills: newReading(), variant: "high" });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-glucose-low");
  });

  it("holds the grey wash hidden until its first frame is drawn", async () => {
    const view = await settledTile("high");
    await view.rerender({ mills: newReading(), variant: "high" });
    const arrival = () => greyWash().element().closest<HTMLElement>(".wash-arrival")!;
    await expect.element(arrival()).toHaveStyle({ opacity: "0" });

    for (const painting of engine.live()) if (painting.artwork === "wash") painting.paint(0);

    await expect.element(arrival()).toHaveClass("drawn");
  });

  it("fades the grey wash out once it settles, leaving the flat range fill", async () => {
    const view = await settledTile("high");
    await view.rerender({ mills: newReading(), variant: "high" });
    await expect.element(greyWash()).toBeInTheDocument();

    for (const painting of engine.live()) painting.paint(1, true);

    await expect
      .element(page.getByTestId("artwork-wash").element().closest<HTMLElement>(".wash-fade")!)
      .toHaveClass("faded");
  });

  it("blooms over the neutral fill when the first reading showed before its status", async () => {
    const view = await render(GlucoseTileWashHarness, {
      mills: undefined,
      variant: "neutral",
      isLoading: true,
    });
    const mills = newReading();
    await view.rerender({ mills, variant: "neutral", isLoading: false });

    await view.rerender({ mills, variant: "high" });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-muted");
  });

  it("keeps the grey wash for a new reading in the same range", async () => {
    const view = await settledTile("high");

    await view.rerender({ mills: newReading(), variant: "high" });

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
    await expect.element(priorFill()).not.toBeInTheDocument();
  });

  it("blooms a reading in another range over the old range's fill", async () => {
    const view = await settledTile("high");

    await view.rerender({ mills: newReading(), variant: "low" });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-glucose-high");
    await expect.element(greyWash()).not.toBeInTheDocument();
  });

  it("blooms over the neutral fill a stale tile showed", async () => {
    const view = await settledTile("high");
    await view.rerender({ isStale: true });
    await expect.element(bloom()).not.toBeInTheDocument();

    await view.rerender({ mills: newReading(), variant: "high", isStale: false });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-muted");
  });

  it("holds the old fill until the bloom covers the tile, then lets it go", async () => {
    const view = await settledTile("high");
    await view.rerender({ mills: newReading(), variant: "low" });
    await expect.element(bloom()).toBeInTheDocument();

    paintBloom(0.5);
    await expect.element(priorFill()).toHaveClass("bg-glucose-high");
    await expect.element(priorFill()).toHaveStyle({ opacity: "1" });

    paintBloom(0.7);
    await expect.element(priorFill(), { timeout: 4000 }).toHaveStyle({ opacity: "0" });
    await expect.element(bloom()).toBeInTheDocument();
  });

  it("settles to one wash per range when the Still preference is chosen mid-reading", async () => {
    await settledTile("high");

    illustrations.current = "still";

    await expect.element(bloom()).not.toBeInTheDocument();
    await expect.element(greyWash()).toBeInTheDocument();
  });

  it("does not replay a bloom cut short by the Still preference when animation comes back", async () => {
    const view = await settledTile("high");
    await view.rerender({ mills: newReading(), variant: "low" });
    paintBloom(0.3);

    illustrations.current = "still";
    await expect.element(bloom()).not.toBeInTheDocument();
    illustrations.current = "animated";

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
    await expect.element(priorFill()).not.toBeInTheDocument();
  });

  it("starts from the range fill the Still preference showed when animation comes back", async () => {
    illustrations.current = "still";
    const view = await render(GlucoseTileWashHarness, {
      mills: undefined,
      variant: "neutral",
      isLoading: true,
    });
    await view.rerender({ mills: newReading(), variant: "high", isLoading: false });
    await view.rerender({ mills: newReading(), variant: "low" });

    illustrations.current = "animated";

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
  });

  it("keeps the grey wash on reconnecting to a reading whose bloom the disconnect cut short", async () => {
    const view = await settledTile("high");
    await view.rerender({ mills: newReading(), variant: "low" });
    paintBloom(0.3);

    await view.rerender({ isDisconnected: true });
    await expect.element(bloom()).not.toBeInTheDocument();
    await view.rerender({ isDisconnected: false });

    await expect.element(greyWash()).toBeInTheDocument();
    await expect.element(bloom()).not.toBeInTheDocument();
  });

  it("blooms a reading in another range over the fill a disconnected tile kept", async () => {
    const view = await settledTile("high");
    await view.rerender({ isDisconnected: true });

    await view.rerender({ mills: newReading(), variant: "low", isDisconnected: false });

    await expect.element(bloom()).toBeInTheDocument();
    await expect.element(priorFill()).toHaveClass("bg-glucose-high");
  });
});
