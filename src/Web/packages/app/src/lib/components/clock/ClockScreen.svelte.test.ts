import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
import Harness from "./ClockScreenHarness.test.svelte";

const staleReading: ClockGlucoseSource = {
  currentBG: 120,
  bgDelta: 0,
  direction: "Flat",
  lastUpdated: Date.now() - 40 * 60_000,
  demoMode: false,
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
  afterEach(() => {
    vi.useRealTimers();
  });

  it("draws the face through the renderer, dark in the light theme", async () => {
    document.documentElement.classList.remove("dark");
    const { container } = await render(Harness, {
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

    await expect.element(page.getByText(/Data is .+ old/)).toBeVisible();
  });

  it.each([
    ["always shown", true],
    ["not always shown", false],
  ])(
    "strikes through a reading that gets too old on screen and states its age, with the time %s",
    async (_name, alwaysShowTime) => {
      vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
      vi.setSystemTime(new Date("2026-11-30T10:14:58Z"));
      await render(Harness, {
        config: {
          rows: [{ elements: [{ type: "sg", size: 40 }] }],
          settings: { staleMinutes: 15, alwaysShowTime },
        },
        glucose: { ...staleReading, lastUpdated: Date.parse("2026-11-30T10:00:00Z") },
      });
      const value = page.getByText("120 mg/dL", { exact: true });

      await vi.advanceTimersByTimeAsync(1_000);
      await expect.element(value).toHaveStyle({ textDecorationLine: "none" });
      expect(page.getByText(/Data is .+ old/).elements()).toHaveLength(0);

      await vi.advanceTimersByTimeAsync(1_000);
      await expect.element(value).toHaveStyle({ textDecorationLine: "line-through" });
      await expect.element(page.getByText("Data is 15m old")).toBeVisible();
    }
  );
});
