import { describe, expect, it } from "vitest";
import {
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { headlines } from "./headlines.svelte.js";

function storyWith(...slides: WrappedSlide[]): WrappedStory {
  return {
    year: 2026,
    unit: WrappedUnit.Mmol,
    hour12: false,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    slides,
  };
}

describe("the coda's headlines", () => {
  it("writes the tower height as the tower slide does", () => {
    const short = storyWith({ kind: WrappedSlideKind.Tower, tower: { metres: 3.14 } });
    expect(headlines([WrappedSlideKind.Tower], short)[0]?.value).toBe("3.1 m");
    const tall = storyWith({ kind: WrappedSlideKind.Tower, tower: { metres: 98.8 } });
    expect(headlines([WrappedSlideKind.Tower], tall)[0]?.value).toBe("99 m");
  });

  it("counts the whole crew, not only the names the API sends", () => {
    const people = Array.from({ length: 8 }, (_, i) => ({ name: `Person ${i}` }));
    const crew = { people, total: 12, alerts: 0 };
    expect(
      headlines([WrappedSlideKind.Crew], storyWith({ kind: WrappedSlideKind.Crew, crew }))[0]?.value
    ).toBe("12");
  });

  it("never counts fewer people than the names the API sends", () => {
    const people = Array.from({ length: 3 }, (_, i) => ({ name: `Person ${i}` }));
    const crew = { people, total: 0, alerts: 0 };
    expect(
      headlines([WrappedSlideKind.Crew], storyWith({ kind: WrappedSlideKind.Crew, crew }))[0]?.value
    ).toBe("3");
  });
});
