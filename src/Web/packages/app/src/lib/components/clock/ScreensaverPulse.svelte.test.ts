import { render } from "vitest-browser-svelte";
import { cdp } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import ScreensaverPulse from "./ScreensaverPulse.svelte";

async function emulateReducedMotion(value: "reduce" | "no-preference") {
  await cdp().send("Emulation.setEmulatedMedia", {
    features: [{ name: "prefers-reduced-motion", value }],
  });
}

function ringOf(container: Element) {
  return container.querySelector("circle")!;
}

function changesTheSize(animation: Animation) {
  const effect = animation.effect;
  if (!(effect instanceof KeyframeEffect)) throw new Error("not a keyframe animation");
  return effect
    .getKeyframes()
    .some((frame) =>
      (["r", "transform", "scale"] as const).some(
        (property) => frame[property] !== undefined && frame[property] !== "none"
      )
    );
}

describe("ScreensaverPulse", () => {
  afterEach(() => cdp().send("Emulation.setEmulatedMedia", { features: [] }));

  it("grows the ring when motion is allowed", async () => {
    await emulateReducedMotion("no-preference");
    const { container } = await render(ScreensaverPulse, {
      x: 10,
      y: 20,
      ondone: vi.fn(),
    });

    const animations = ringOf(container).getAnimations();
    expect(animations).toHaveLength(1);
    expect(changesTheSize(animations[0])).toBe(true);
  });

  it("holds the ring at one size under reduced motion, and still ends its animation", async () => {
    await emulateReducedMotion("reduce");
    const ondone = vi.fn();
    const { container } = await render(ScreensaverPulse, { x: 10, y: 20, ondone });

    const animations = ringOf(container).getAnimations();
    expect(animations).toHaveLength(1);
    expect(changesTheSize(animations[0])).toBe(false);
    expect(ondone).not.toHaveBeenCalled();

    animations[0].finish();
    await vi.waitFor(() => expect(ondone).toHaveBeenCalledOnce());
  });

  it("reports done when the animation is cancelled", async () => {
    await emulateReducedMotion("no-preference");
    const ondone = vi.fn();
    const { container } = await render(ScreensaverPulse, { x: 10, y: 20, ondone });
    const [animation] = ringOf(container).getAnimations();
    await animation.ready;
    await new Promise((resolve) => requestAnimationFrame(resolve));

    animation.cancel();

    await vi.waitFor(() => expect(ondone).toHaveBeenCalledOnce());
  });
});
