import { render } from "vitest-browser-svelte";
import { expect, it, vi } from "vitest";
import DotField from "./DotField.svelte";
import { Registry } from "./dot-field.svelte.js";
import type { Mouse } from "./push.js";

vi.mock("svelte/motion", () => ({ prefersReducedMotion: { current: true } }));

it("leaves the dots where they are for a reader who wants less motion", async () => {
  let drawn: string[] = [];
  vi.spyOn(CanvasRenderingContext2D.prototype, "clearRect").mockImplementation(() => {
    drawn = [];
  });
  vi.spyOn(CanvasRenderingContext2D.prototype, "arc").mockImplementation((x, y) => {
    drawn.push(`${x} ${y}`);
  });
  let mouse: Mouse | undefined = undefined;
  const asked = vi.fn(() => mouse);
  await render(DotField, {
    slide: {},
    dots: [{ day: 0, minute: 300, mgdl: 110 }],
    days: 2,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    registry: new Registry(),
    mouse: asked,
  });
  await expect.poll(() => drawn.length).toBe(1);
  await new Promise((done) => setTimeout(done, 900));
  const [place] = drawn;
  const [x, y] = place!.split(" ").map(Number);

  mouse = { x: x! + 5, y: y!, pressed: true };
  dispatchEvent(new Event("resize"));
  await new Promise((done) => setTimeout(done, 900));

  expect(drawn).toEqual([place]);
  expect(asked).not.toHaveBeenCalled();
});
