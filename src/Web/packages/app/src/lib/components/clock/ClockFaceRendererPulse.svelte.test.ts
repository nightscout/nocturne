import { render } from "vitest-browser-svelte";
import { describe, expect, it, vi } from "vitest";
import type { ClockFaceConfig } from "#lib/api/index.js";
import type { ClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
import { resolveChartThresholds } from "@nocturne/charts/core";
import Harness from "./ClockFaceRendererHarness.test.svelte";

const mathStub = vi.hoisted(() => ({ hits: 1 }));

vi.mock("#lib/components/clock/screensaver-math.js", async (importOriginal) => {
  const original =
    await importOriginal<
      typeof import("#lib/components/clock/screensaver-math.js")
    >();
  return {
    ...original,
    advance: (...args: Parameters<typeof original.advance>) => {
      const result = original.advance(...args);
      if (mathStub.hits <= 0) return result;
      mathStub.hits -= 1;
      return { ...result, hitLeft: true, hitTop: true };
    },
  };
});

const config: ClockFaceConfig = {
  rows: [{ elements: [{ type: "time", size: 20 }] }],
  settings: { timeFormat: "24" },
};

const glucose: ClockGlucoseSource = {
  currentBG: 100,
  bgDelta: 0,
  direction: "Flat",
  lastUpdated: Date.now(),
  demoMode: false,
  thresholds: resolveChartThresholds(),
};

describe("ClockFaceRenderer corner pulse", () => {
  it("shows a pulse on a corner hit and removes it when its animation ends", async () => {
    const { container } = render(Harness, {
      config,
      glucose,
      screensaver: true,
    });

    await vi.waitFor(() =>
      expect(container.querySelector("circle")).not.toBeNull()
    );
    const animations = container.querySelector("circle")!.getAnimations();
    expect(animations).toHaveLength(1);

    animations[0].finish();

    await vi.waitFor(() =>
      expect(container.querySelector("circle")).toBeNull()
    );
  });

  it("drops a pulse still running when the screensaver is switched off, so it does not replay", async () => {
    mathStub.hits = 1;
    const { container, rerender } = render(Harness, {
      config,
      glucose,
      screensaver: true,
    });
    await vi.waitFor(() =>
      expect(container.querySelector("circle")).not.toBeNull()
    );

    await rerender({ config, glucose, screensaver: false });
    await rerender({ config, glucose, screensaver: true });

    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(container.querySelector("circle")).toBeNull();
  });
});
