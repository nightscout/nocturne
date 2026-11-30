import { render } from "vitest-browser-svelte";
import { cdp } from "vitest/browser";
import { flushSync } from "svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import { navigation } from "#lib/test-stubs/navigating.svelte.js";
import NavigationProgress from "./NavigationProgress.svelte";

async function emulateReducedMotion(value: "reduce" | "no-preference") {
  await cdp().send("Emulation.setEmulatedMedia", {
    features: [{ name: "prefers-reduced-motion", value }],
  });
}

function barAnimations(container: Element) {
  const bar = container.querySelector(".bar");
  expect(bar, "no progress bar while navigating").not.toBeNull();
  return bar!.getAnimations();
}

function growsTheWidth(animation: Animation) {
  const effect = animation.effect;
  if (!(effect instanceof KeyframeEffect))
    throw new Error("not a keyframe animation");
  return effect.getKeyframes().some((frame) => frame.width !== undefined);
}

function repeatsForever(animation: Animation) {
  return animation.effect?.getComputedTiming().iterations === Infinity;
}

describe("NavigationProgress", () => {
  afterEach(async () => {
    navigation.to = null;
    await cdp().send("Emulation.setEmulatedMedia", { features: [] });
  });

  it("grows the bar then pulses it forever when motion is allowed", async () => {
    await emulateReducedMotion("no-preference");
    navigation.to = {};
    const { container } = render(NavigationProgress);
    flushSync();

    const animations = barAnimations(container);
    expect(animations.some(growsTheWidth)).toBe(true);
    expect(animations.some(repeatsForever)).toBe(true);
  });

  it("holds the bar still while a navigation is pending under reduced motion", async () => {
    await emulateReducedMotion("reduce");
    navigation.to = {};
    const { container } = render(NavigationProgress);
    flushSync();

    const bar = container.querySelector<HTMLElement>(".bar")!;
    const animations = barAnimations(container);
    expect(animations.filter(growsTheWidth)).toHaveLength(0);
    expect(animations.filter(repeatsForever)).toHaveLength(0);
    expect(getComputedStyle(bar).width).not.toBe("0px");
  });

  it("sets the bar to full width without a width transition under reduced motion", async () => {
    await emulateReducedMotion("reduce");
    navigation.to = {};
    const { container } = render(NavigationProgress);
    flushSync();
    expect(container.querySelector(".bar")).not.toBeNull();

    navigation.to = null;
    await vi.waitFor(() =>
      expect(container.querySelector(".completing")).not.toBeNull()
    );

    const bar = container.querySelector<HTMLElement>(".bar")!;
    expect(parseFloat(getComputedStyle(bar).transitionDuration)).toBe(0);
    expect(
      bar
        .getAnimations()
        .filter(
          (animation) =>
            animation instanceof CSSTransition &&
            animation.transitionProperty === "width"
        )
    ).toHaveLength(0);
  });
});
