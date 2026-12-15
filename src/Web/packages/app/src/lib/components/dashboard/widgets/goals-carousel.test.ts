import { describe, expect, it } from "vitest";
import { SWIPE_DISTANCE, step, swipeStep } from "./goals-carousel.js";

describe("the goals carousel", () => {
  it("steps forward and back, round from the last goal to the first", () => {
    expect(step(0, 1, 3)).toBe(1);
    expect(step(2, 1, 3)).toBe(0);
    expect(step(0, -1, 3)).toBe(2);
    expect(step(1, -1, 3)).toBe(0);
  });

  it("stays on the only goal, and on the first of none", () => {
    expect(step(0, 1, 1)).toBe(0);
    expect(step(0, -1, 1)).toBe(0);
    expect(step(0, 1, 0)).toBe(0);
  });

  it("shows the next goal for a swipe to the left and the previous for one to the right", () => {
    expect(swipeStep(-SWIPE_DISTANCE)).toBe(1);
    expect(swipeStep(SWIPE_DISTANCE + 20)).toBe(-1);
  });

  it("does not move for a touch shorter than a swipe", () => {
    expect(swipeStep(0)).toBe(0);
    expect(swipeStep(SWIPE_DISTANCE - 1)).toBe(0);
    expect(swipeStep(-(SWIPE_DISTANCE - 1))).toBe(0);
  });
});
