import { describe, expect, it } from "vitest";
import { MAX_FRAME_SECONDS, advance, frameSeconds } from "./frame-clock.js";

describe("the slide clock", () => {
  it("moves by the time between two frames", () => {
    expect(frameSeconds(1000, 1050)).toBeCloseTo(0.05);
  });

  it("moves at most one short step after a long gap, as when a hidden tab comes back", () => {
    expect(frameSeconds(1000, 11_000)).toBe(MAX_FRAME_SECONDS);
    expect(advance(0.2, frameSeconds(1000, 11_000), 10)).toBeCloseTo(0.21);
  });

  it("never runs backwards", () => {
    expect(frameSeconds(2000, 1000)).toBe(0);
  });

  it("ends the slide at 1", () => {
    expect(advance(0.99, 0.1, 1)).toBe(1);
  });
});
