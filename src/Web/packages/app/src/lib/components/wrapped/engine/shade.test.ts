import { describe, expect, it } from "vitest";
import { CHAPTER_IDS } from "./chapter-ids.js";
import { DARKEST, shadeFor } from "./shade.js";

const ENDS = Array.from({ length: 101 }, (_, i) => i / 100);

describe("the shade behind the words", () => {
  it("leaves the night as it is until the words reach the horizon", () => {
    expect(shadeFor("Meals", 0.76)).toBe(0);
    expect(shadeFor("Meals", 0.84)).toBeGreaterThan(0);
    expect(shadeFor("Meals", 0.95)).toBe(DARKEST);
  });

  it("is weaker at dawn the more of the sky the words leave free", () => {
    expect(shadeFor("Crew", 0.6)).toBeCloseTo(0.15);
    expect(shadeFor("Crew", 0.75)).toBeGreaterThan(shadeFor("Crew", 0.6));
    expect(shadeFor("Crew", 1)).toBe(DARKEST);
  });

  it("leaves the sunrise of the coda alone", () => {
    for (const end of ENDS) expect(shadeFor("Coda", end)).toBe(0);
  });

  it("never jumps from one height to the next", () => {
    for (const chapter of CHAPTER_IDS)
      ENDS.slice(1).forEach((end, i) => {
        const step = shadeFor(chapter, end) - shadeFor(chapter, ENDS[i]!);
        expect(step).toBeGreaterThanOrEqual(0);
        expect(step).toBeLessThan(0.05);
      });
  });
});
