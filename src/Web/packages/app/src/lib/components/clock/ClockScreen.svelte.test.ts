import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { resolveChartThresholds } from "@nocturne/charts/core";
import type { ClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
import Harness from "./ClockScreenHarness.test.svelte";

const staleReading: ClockGlucoseSource = {
  currentBG: 120,
  bgDelta: 0,
  direction: "Flat",
  lastUpdated: Date.now() - 40 * 60_000,
  demoMode: false,
  thresholds: resolveChartThresholds(),
};

/** Relative luminance of a computed colour, 0 for black to 1 for white, read off a canvas. */
function luminance(color: string) {
  const context = document.createElement("canvas").getContext("2d")!;
  context.fillStyle = color;
  context.fillRect(0, 0, 1, 1);
  const [r, g, b] = [...context.getImageData(0, 0, 1, 1).data].slice(0, 3).map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

describe("ClockScreen", () => {
  it("draws the face through the renderer, dark with readable text in the light theme", async () => {
    document.documentElement.classList.remove("dark");
    const { container } = render(Harness, {
      config: {
        rows: [{ elements: [{ type: "sg", size: 40 }] }],
        settings: { staleMinutes: 15, alwaysShowTime: true },
      },
      glucose: staleReading,
    });

    const rows = container.querySelector("[data-testid='clock-face-rows']");
    expect(rows).not.toBeNull();
    const face = rows!.parentElement!;
    expect(luminance(getComputedStyle(face).backgroundColor)).toBeLessThan(0.05);

    const age = page.getByText(/Data is .+ old/);
    await expect.element(age).toBeVisible();
    expect(luminance(getComputedStyle(age.element()).color)).toBeGreaterThan(0.6);
  });
});
