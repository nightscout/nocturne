import { describe, expect, it } from "vitest";
import { Push, type Mouse } from "./push.js";

const FRAME = 1 / 60;
const HOME = { x: 200, y: 100 };

/** Where the one dot of `push` is drawn after `frames` more frames. */
function after(push: Push, mouse: Mouse | undefined, frames: number, seconds = FRAME) {
  let at = { ...HOME };
  for (let f = 0; f < frames; f++) {
    at = { ...HOME };
    push.startFrame(mouse);
    push.apply(0, at, mouse, seconds);
  }
  return at;
}
const mouseAt = (dx: number, dy: number, pressed = false): Mouse => ({
  x: HOME.x + dx,
  y: HOME.y + dy,
  pressed,
});

describe("the push of the mouse", () => {
  it.each([
    [40, 0, false, -20, 0],
    [40, 0, true, -60, 0],
    [0, -20, false, 0, 30],
    [24, 32, false, -12, -16],
  ])("sends a dot %i, %i from it straight away", (dx, dy, pressed, x, y) => {
    const at = after(new Push(1), mouseAt(dx, dy, pressed), 200);
    expect(at.x - HOME.x).toBeCloseTo(x, 3);
    expect(at.y - HOME.y).toBeCloseTo(y, 3);
  });

  it("leaves a dot 80 px away or further where it is", () => {
    const push = new Push(1);
    expect(after(push, mouseAt(80, 0), 10)).toEqual(HOME);
    expect(push.displaced).toBe(false);
  });

  it("pushes a dot right under the mouse by the whole distance", () => {
    const at = after(new Push(1), mouseAt(0, 0), 200);
    expect(Math.hypot(at.x - HOME.x, at.y - HOME.y)).toBeCloseTo(40, 3);
  });

  it("eases in at 0.15 and back at 0.06 per frame", () => {
    const push = new Push(1);
    const first = 20 * (1 - Math.exp(-0.15));
    expect(HOME.x - after(push, mouseAt(40, 0), 1).x).toBeCloseTo(first, 6);
    expect(HOME.x - after(push, undefined, 1).x).toBeCloseTo(first * Math.exp(-0.06), 6);
  });

  it("moves as far in the same time at every frame rate", () => {
    const fast = after(new Push(1), mouseAt(40, 0), 12, 1 / 120);
    const slow = after(new Push(1), mouseAt(40, 0), 3, 1 / 30);
    expect(fast.x).toBeCloseTo(slow.x, 6);
  });

  it("brings a dot back to exactly its own place, and then rests", () => {
    const push = new Push(1);
    after(push, mouseAt(10, 5, true), 60);
    expect(push.displaced).toBe(true);

    expect(after(push, undefined, 200)).toEqual(HOME);
    expect(push.displaced).toBe(false);
    expect(push.startFrame(undefined)).toBe(false);
  });
});
