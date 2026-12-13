import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: (await import("#lib/test-stubs/reduced-motion.svelte.js"))
    .prefersReducedMotion,
}));
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getPresentation: () => "animated",
  WARM_IDLE_TIMEOUT_MS: 0,
  getEngineHost: () => ({ ready: true, booting: null }),
}));

import { fakePlayer } from "#lib/test-stubs/Artwork.test-stub.svelte";
import { motion } from "#lib/test-stubs/reduced-motion.svelte.js";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import HubPainting from "./HubPainting.svelte";

const artwork = () => page.getByTestId("artwork");

beforeEach(() => {
  motion.reduced = false;
  illustrations.current = "animated";
  fakePlayer.seeks = [];
  fakePlayer.plays = 0;
  Object.assign(fakePlayer.state, {
    mode: "live",
    motion: "full",
    progress: 0,
    playing: false,
    finished: false,
  });
});

describe("HubPainting", () => {
  it("shows the dawn ridges at its stop, as a sixth of the linear timeline", async () => {
    render(HubPainting, { stop: 3 });

    await expect.element(artwork()).toHaveAttribute("data-artwork", "hub-dawn-ridges");
    await expect.element(artwork()).toHaveAttribute("data-autoplay", "never");
    await expect.poll(() => fakePlayer.seeks).toEqual([0.5]);
    expect(fakePlayer.plays).toBe(0);
  });

  it("paints forward from a stop already seen to the next one", async () => {
    render(HubPainting, { stop: 4, from: 3 });

    await expect.poll(() => fakePlayer.plays).toBe(1);
    expect(fakePlayer.seeks).toEqual([0.5]);

    fakePlayer.state.progress = 4 / 6;
    fakePlayer.present();

    expect(fakePlayer.seeks.at(-1)).toBe(4 / 6);
    expect(fakePlayer.state.playing).toBe(false);
  });

  it("advances when an item is resolved while it is on screen", async () => {
    const view = render(HubPainting, { stop: 2 });
    await expect.poll(() => fakePlayer.seeks).toEqual([2 / 6]);

    await view.rerender({ stop: 3 });

    await expect.poll(() => fakePlayer.plays).toBe(1);
  });

  it("jumps rather than paints under reduced motion, on the baked strip", async () => {
    motion.reduced = true;
    fakePlayer.state.motion = "reduced";

    render(HubPainting, { stop: 5, from: 2 });

    await expect.element(artwork()).toHaveAttribute("data-mode", "baked");
    await expect.poll(() => fakePlayer.seeks).toEqual([5 / 6]);
    expect(fakePlayer.plays).toBe(0);
  });

  it("follows the OS setting changing while it is shown", async () => {
    render(HubPainting, { stop: 3 });
    await expect.element(artwork()).toHaveAttribute("data-mode", "auto");

    motion.reduced = true;
    await expect.element(artwork()).toHaveAttribute("data-mode", "baked");

    motion.reduced = false;
    await expect.element(artwork()).toHaveAttribute("data-mode", "auto");
  });

  it("takes the baked strip while illustrations are not animated", async () => {
    illustrations.current = "still";

    render(HubPainting, { stop: 3 });

    await expect.element(artwork()).toHaveAttribute("data-mode", "baked");
  });

  it("stays out of sight when only the finished still can be shown, and says so at once", async () => {
    fakePlayer.state.mode = "static";
    const onpainted = vi.fn();

    render(HubPainting, { stop: 1, onpainted });

    await expect.element(artwork()).toHaveClass("hidden");
    expect(fakePlayer.seeks).toEqual([]);
    expect(onpainted).toHaveBeenCalledWith(1);
  });

  it("comes into sight only on its stop's frame once the still drawn while the engine was cold goes live", async () => {
    fakePlayer.state.mode = "static";
    const onpainted = vi.fn();
    render(HubPainting, { stop: 2, onpainted });
    await expect.element(artwork()).toHaveClass("hidden");
    onpainted.mockClear();

    fakePlayer.goLive();

    await expect.poll(() => fakePlayer.seeks.at(-1)).toBe(2 / 6);
    await expect.element(artwork()).toHaveClass("invisible");
    await expect.element(artwork()).not.toHaveClass("hidden");
    fakePlayer.present(true);
    await expect.element(artwork()).toHaveClass("invisible");
    expect(onpainted).not.toHaveBeenCalled();

    fakePlayer.present();

    await expect.element(artwork()).not.toHaveClass("invisible");
    await expect.element(artwork()).not.toHaveClass("hidden");
    expect(onpainted).toHaveBeenCalledWith(2);
  });

  it("reports a painted-forward stop only once the frame at its exact position is presented", async () => {
    const onpainted = vi.fn();
    render(HubPainting, { stop: 6, from: 5, onpainted });
    await expect.poll(() => fakePlayer.plays).toBe(1);

    fakePlayer.state.progress = 0.9;
    fakePlayer.present();
    expect(fakePlayer.seeks).toEqual([5 / 6]);

    fakePlayer.state.progress = 1;
    fakePlayer.present();
    expect(fakePlayer.seeks.at(-1)).toBe(1);
    fakePlayer.present(true);
    expect(onpainted).not.toHaveBeenCalled();

    fakePlayer.present();
    expect(onpainted.mock.calls).toEqual([[6]]);
  });

  it("settles on the last stop when the play finishes just short of it", async () => {
    const onpainted = vi.fn();
    render(HubPainting, { stop: 6, from: 5, onpainted });
    await expect.poll(() => fakePlayer.plays).toBe(1);

    Object.assign(fakePlayer.state, { progress: 0.999, finished: true });
    fakePlayer.present();
    expect(fakePlayer.seeks.at(-1)).toBe(1);

    fakePlayer.present();
    expect(onpainted.mock.calls).toEqual([[6]]);
  });

  it("reports a jumped-to stop only once the frame showing it is presented", async () => {
    const onpainted = vi.fn();
    render(HubPainting, { stop: 3, onpainted });
    await expect.poll(() => fakePlayer.seeks).toEqual([0.5]);

    fakePlayer.present(true);
    expect(onpainted).not.toHaveBeenCalled();

    fakePlayer.present();
    expect(onpainted.mock.calls).toEqual([[3]]);
  });

  it("shows half the first stage when nothing is resolved", async () => {
    render(HubPainting, { stop: 0.5 });

    await expect.poll(() => fakePlayer.seeks).toEqual([0.5 / 6]);
  });
});
