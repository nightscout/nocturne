import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import { EngineHost } from "water-ui";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import { CHAPTERS } from "./chapters.js";
import { HORIZONS, type HorizonPalette } from "./paintings.js";
import Sky from "./Sky.svelte";

const horizon = (palette: HorizonPalette) =>
  document.querySelector<HTMLImageElement>(`img[data-palette="${palette}"]`);
const shown = (palette: HorizonPalette) => horizon(palette)?.classList.contains("shown");
const layers = () => document.querySelectorAll(".layer");

afterEach(() => {
  illustrations.current = "animated";
});

describe("Sky", () => {
  it("shows the chapter's painted horizon, and has the next one loaded before its chapter", async () => {
    const acquire = vi.spyOn(EngineHost.prototype, "acquire");
    const view = await render(Sky, { chapter: "Cover", ahead: ["dusk", "moonlight"] });
    await vi.waitFor(() => expect(shown("dusk")).toBe(true));
    await vi.waitFor(() => expect(horizon("moonlight")?.naturalWidth).toBeGreaterThan(0));
    expect(shown("moonlight")).toBe(false);

    await view.rerender({ chapter: "Moments" });
    await vi.waitFor(() => expect(shown("moonlight")).toBe(true));
    expect(shown("dusk")).toBe(false);
    expect(acquire).not.toHaveBeenCalled();
  });

  it("shows no horizon with illustrations off", async () => {
    illustrations.current = "off";
    await render(Sky, { chapter: "Cover" });
    await vi.waitFor(() => expect(horizon("dusk")?.naturalWidth).toBeGreaterThan(0));
    expect(shown("dusk")).toBe(false);

    illustrations.current = "still";
    await vi.waitFor(() => expect(shown("dusk")).toBe(true));
  });

  it("has a picture with paint in it for every chapter", async () => {
    const context = new OffscreenCanvas(64, 8).getContext("2d")!;
    for (const { palette } of Object.values(CHAPTERS)) {
      const image = new Image();
      image.src = HORIZONS[palette];
      await image.decode();
      context.clearRect(0, 0, 64, 8);
      context.drawImage(image, 0, 0, 64, 8);
      const { data } = context.getImageData(0, 0, 64, 8);
      expect(data.some((_, i) => i % 4 === 3 && data[i]! > 40)).toBe(true);
    }
  });

  it("fades the new chapter's sky in over the last one, then lets the last one go", async () => {
    const view = await render(Sky, { chapter: "Cover" });
    expect(layers()).toHaveLength(1);

    await view.rerender({ chapter: "Numbers" });
    expect(layers()).toHaveLength(2);

    layers()[1]!.dispatchEvent(new AnimationEvent("animationend", { bubbles: true }));
    await vi.waitFor(() => expect(layers()).toHaveLength(1));
  });
});
