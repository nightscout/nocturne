import { render } from "vitest-browser-svelte";
import { describe, expect, it, vi } from "vitest";
import {
  WrappedArchetype,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { CHAPTER_IDS, type ChapterId } from "../engine/chapter-ids.js";
import { chapterTitle } from "../engine/chapter-titles.svelte.js";
import type { SlideEntry } from "../engine/story.js";
import { PAYLOADS } from "./slide-payloads.fixtures.js";
import SlideOnScreen from "./SlideOnScreen.test.svelte";

// Numbers are formatted in the viewer's locale; the payloads' longest forms are en-US's.
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

const K = WrappedSlideKind;

/** The payloads, with each count at the most a full year gives. */
const LARGEST: Partial<Record<WrappedSlideKind, Partial<WrappedSlide>>> = {
  [K.Readings]: { readings: { count: 105_120 } },
  [K.Decisions]: { decisions: { doses: 21_900, meals: 10_950 } },
  [K.Loop]: { loop: { changes: 105_120, unannounced: 1_095 } },
  [K.LongestRun]: { longestRun: { ...PAYLOADS[K.LongestRun]!.longestRun, hours: 8_760 } },
  [K.SteadyMeals]: { steadyMeals: { count: 10_950, percent: 100, curves: [] } },
  [K.Compression]: { compression: { count: 1_095 } },
  [K.NeverSeen]: {
    neverSeen: {
      value: 175,
      seen: 110,
      of: 111,
      histogramFrom: 70,
      histogramStep: 1,
      counts: Array.from({ length: 111 }, (_, i) => (i === 105 ? 0 : 400 + i)),
    },
  },
  [K.Coda]: {
    coda: {
      archetype: WrappedArchetype.WeekendRider,
      readings: 105_120,
      tirPercent: 100,
      headlines: [K.Steps, K.Heartbeats, K.Tower],
    },
  },
};

const slideOf = (kind: WrappedSlideKind): WrappedSlide =>
  ({ kind, seconds: 7, ...PAYLOADS[kind], ...LARGEST[kind] }) as WrappedSlide;

const KINDS = Object.values(K).filter((kind) => kind !== K.Cover);
const slides = [...KINDS.map(slideOf), slideOf(K.Cover)];

const story: WrappedStory = {
  year: 2026,
  final: true,
  unit: WrappedUnit.Mgdl,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: Array.from({ length: 365 }, (_, day) => ({
    day,
    date: new Date(Date.UTC(2026, 0, 1 + day)).toISOString().slice(0, 10),
    tirPercent: 50 + (day % 50),
    full: day % 40 === 0,
    coverage: 1,
  })),
  dots: Array.from({ length: 1460 }, (_, i) => ({
    day: Math.floor(i / 4),
    minute: (i % 4) * 360 + 90,
    mgdl: 60 + ((i * 37) % 200),
  })),
  slides,
};

const entryOf = (slide: WrappedSlide): SlideEntry<WrappedSlide> => ({
  type: "slide",
  chapter: "Numbers",
  seconds: 7,
  slide,
});

/** The words of `root` that run past its sides, each with how far. */
function overflowing(root: Element): string[] {
  const box = root.getBoundingClientRect();
  const out: string[] = [];
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.textContent?.trim();
    if (!text || node.parentElement?.closest(".sr-only")) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    for (const rect of range.getClientRects()) {
      if (rect.width > 0 && (rect.right > box.right + 0.5 || rect.left < box.left - 0.5)) {
        out.push(
          `${text.slice(0, 40)} (${Math.round(rect.left - box.left)} to ${Math.round(rect.right - box.left)})`
        );
        break;
      }
    }
  }
  return out;
}

const chapters = CHAPTER_IDS.filter((id): id is ChapterId => id !== "Cover" && id !== "Coda");

describe("every slide and chapter card at a phone's width", () => {
  it.each([324, 360, 412])("keeps its words inside a %i px screen", async (width) => {
    await document.fonts.ready;
    const runs: Record<string, string[]> = {};
    for (const slide of slides) {
      const screen = await render(SlideOnScreen, {
        entry: entryOf(slide),
        story,
        chapters,
        width,
        height: 700,
      });
      const section = screen.container.querySelector("[data-story-slide]")!;
      await expect.poll(() => section.textContent?.trim().length ?? 0).toBeGreaterThan(0);
      const out = overflowing(section);
      if (out.length > 0) runs[slide.kind!] = out;
      await screen.unmount();
    }
    for (const chapter of chapters) {
      const card = { chapter, title: chapterTitle(chapter, slides) };
      const screen = await render(SlideOnScreen, {
        entry: entryOf(slides[0]!),
        story,
        card,
        width,
        height: 700,
      });
      const section = screen.container.querySelector("[data-story-slide]")!;
      await expect.poll(() => section.textContent?.trim().length ?? 0).toBeGreaterThan(0);
      const out = overflowing(section);
      if (out.length > 0) runs[`${chapter} card`] = out;
      await screen.unmount();
    }
    expect(JSON.stringify(runs, null, 1)).toBe("{}");
  });
});
