import { render } from "vitest-browser-svelte";
import { describe, expect, it, vi } from "vitest";

vi.mock("water-ui", async () => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return { mountPlayer: fake.mountPlayer };
});
vi.mock("./horizon-wash.js", () => ({
  horizonScene: (
    _module: unknown,
    _width: number,
    _height: number,
    { palette }: { palette: string }
  ) => palette,
}));

import { engine } from "#lib/test-stubs/Watercolour.test-stub.svelte";
import Sky from "./Sky.svelte";

const painting = (palette: string) => engine.live().find((p) => p.scene === palette);
const horizon = (palette: string) =>
  document.querySelector(`[data-palette="${palette}"]`)?.parentElement;
const layers = () => document.querySelectorAll(".layer");

describe("Sky", () => {
  it("shows a horizon once its still is painted, then paints the story's next one", async () => {
    await render(Sky, { chapter: "Cover", ahead: ["dusk", "moonlight"] });
    await vi.waitFor(() => expect(painting("dusk")).toBeDefined());
    expect(painting("moonlight")).toBeUndefined();
    expect(horizon("dusk")?.classList.contains("shown")).toBe(false);

    painting("dusk")!.paint(1, true);
    await vi.waitFor(() => expect(horizon("dusk")?.classList.contains("shown")).toBe(true));
    await vi.waitFor(() => expect(painting("moonlight")).toBeDefined(), { timeout: 5000 });
    expect(horizon("moonlight")?.classList.contains("shown")).toBe(false);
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
