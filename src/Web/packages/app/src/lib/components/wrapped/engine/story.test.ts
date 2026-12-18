import { describe, expect, it } from "vitest";
import {
  CHAPTER_CARD_SECONDS,
  DEFAULT_SLIDE_SECONDS,
  progressGroups,
  segmentFill,
  storyChapters,
  storyEntries,
} from "./story.js";

const s = (kind: string, chapter: string, seconds = 7) => ({ kind, chapter, seconds });

describe("storyEntries", () => {
  it("opens each carded chapter with a card, and not the cover or the coda", () => {
    const entries = storyEntries([
      s("cover", "Cover", 10),
      s("readings", "Numbers"),
      s("kit", "Numbers"),
      s("bestDay", "Moments"),
      s("coda", "Coda", 30),
    ]);

    expect(entries.map((e) => (e.type === "card" ? `[${e.chapter}]` : e.slide.kind))).toEqual([
      "cover",
      "[Numbers]",
      "readings",
      "kit",
      "[Moments]",
      "bestDay",
      "coda",
    ]);
  });

  it("gives a card the chapter card's seconds and a slide its own", () => {
    const [card, slide] = storyEntries([s("readings", "Numbers", 9)]);
    expect(card).toMatchObject({ type: "card", seconds: CHAPTER_CARD_SECONDS });
    expect(slide).toMatchObject({ type: "slide", seconds: 9 });
  });

  it("gives a slide with no seconds the default", () => {
    const [, slide] = storyEntries([{ kind: "readings", chapter: "Numbers" }]);
    expect(slide!.seconds).toBe(DEFAULT_SLIDE_SECONDS);
  });

  it("opens a chapter again when the story comes back to it", () => {
    const entries = storyEntries([s("a", "Numbers"), s("b", "Moments"), s("c", "Numbers")]);
    expect(entries.filter((e) => e.type === "card").map((e) => e.chapter)).toEqual([
      "Numbers",
      "Moments",
      "Numbers",
    ]);
  });

  it("keeps a slide of an unknown chapter in the chapter before it", () => {
    const entries = storyEntries([s("a", "Numbers"), s("b", "Later")]);
    expect(entries.map((e) => e.chapter)).toEqual(["Numbers", "Numbers", "Numbers"]);
  });

  it("makes each entry once, so its identity can key a formation", () => {
    const slides = [s("cover", "Cover"), s("readings", "Numbers")];
    const entries = storyEntries(slides);
    expect(new Set(entries).size).toBe(entries.length);
  });
});

describe("progressGroups", () => {
  it("makes a segment per chapter after the cover, holding its card and slides", () => {
    const entries = storyEntries([
      s("cover", "Cover"),
      s("a", "Numbers"),
      s("b", "Numbers"),
      s("c", "Moments"),
      s("coda", "Coda"),
    ]);
    expect(progressGroups(entries)).toEqual([[1, 2, 3], [4, 5], [6]]);
  });
});

describe("segmentFill", () => {
  it("is full behind the current entry, empty ahead of it, and part-way through its own", () => {
    expect(segmentFill([1, 2, 3], 4, 0)).toBe(1);
    expect(segmentFill([1, 2, 3], 0, 0.5)).toBe(0);
    expect(segmentFill([1, 2, 3], 2, 0.5)).toBeCloseTo(0.5);
  });
});

describe("storyChapters", () => {
  it("lists the carded chapters the story runs through, once each, in order", () => {
    const entries = storyEntries([
      s("cover", "Cover"),
      s("a", "Numbers"),
      s("b", "Odd"),
      s("c", "Numbers"),
      s("coda", "Coda"),
    ]);
    expect(storyChapters(entries)).toEqual(["Numbers", "Odd"]);
  });
});
