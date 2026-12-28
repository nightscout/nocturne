import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { PAYLOADS } from "../slides/slide-payloads.fixtures.js";
import SlideOnScreen from "../slides/SlideOnScreen.test.svelte";

const K = WrappedSlideKind;

// Every value on the way is as wide as it can be: 108 is wider than the 111 it counts to.
const COUNTING: Partial<Record<WrappedSlideKind, Partial<WrappedSlide>>> = {
  [K.Readings]: { readings: { count: 111_111 } },
  [K.Decisions]: { decisions: { doses: 11_111, meals: 1_111 } },
  [K.Loop]: { loop: { changes: 111_111, unannounced: 41 } },
  [K.LongestRun]: { longestRun: { ...PAYLOADS[K.LongestRun]!.longestRun, hours: 111 } },
  [K.SteadyMeals]: { steadyMeals: { count: 1_111, percent: 44, curves: [] } },
  [K.Compression]: { compression: { count: 111 } },
  [K.ComingBack]: { comingBack: { lows: 286, medianMinutes: 111, recoveries: [12, 18, 30] } },
  [K.Teacup]: { teacup: { units: 11_111, millilitres: 111 } },
  [K.RepeatedDigits]: {
    repeatedDigits: {
      values: [77, 88, 99],
      labels: [77, 88, 99],
      times: 11_111,
      histogramFrom: 54,
      histogramStep: 1,
      counts: Array.from({ length: 147 }, () => 5),
    },
  },
};

const story = (unit: WrappedUnit): WrappedStory => ({
  year: 2026,
  unit,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [{ day: 0, date: "2026-01-01", tirPercent: 50, full: true, coverage: 1 }],
  dots: [{ day: 0, minute: 90, mgdl: 120 }],
  slides: [],
});

/** Where every other element and line of text of the slide is. */
function layout(root: Element): string {
  const at: string[] = [];
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.textContent!.trim();
    // The figure itself is what changes.
    if (!text || /^[\d,.]+$/.test(text)) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    for (const r of range.getClientRects())
      at.push(`${text.slice(0, 20)} ${r.x.toFixed(1)} ${r.y.toFixed(1)} ${r.width.toFixed(1)}`);
  }
  for (const el of root.querySelectorAll(".plot")) {
    const r = el.getBoundingClientRect();
    at.push(
      `plot ${r.x.toFixed(1)} ${r.y.toFixed(1)} ${r.width.toFixed(1)} ${r.height.toFixed(1)}`
    );
  }
  return at.join("\n");
}

describe("a figure that counts up", () => {
  afterEach(() => vi.unstubAllGlobals());

  const kinds = Object.keys(COUNTING) as WrappedSlideKind[];
  it.each([
    ...kinds.map((kind) => [kind, WrappedUnit.Mgdl] as const),
    [K.RepeatedDigits, WrappedUnit.Mmol] as const,
  ])("moves nothing around it on the %s slide in %s", async (kind, unit) => {
    await document.fonts.ready;
    const still = document.createElement("style");
    still.textContent = "* { animation: none !important; transition: none !important }";
    document.head.append(still);
    const frames: FrameRequestCallback[] = [];
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) =>
      frames.push(callback)
    );
    vi.stubGlobal("cancelAnimationFrame", () => {});
    const start = performance.now();
    const { container } = await render(SlideOnScreen, {
      entry: {
        type: "slide",
        chapter: "Numbers",
        seconds: 7,
        slide: { kind, seconds: 7, ...COUNTING[kind] } as WrappedSlide,
      },
      story: story(unit),
      width: 390,
    });
    const section = container.querySelector("[data-story-slide]")!;
    const frame = (at: number) => frames.splice(0).forEach((callback) => callback(start + at));
    expect(frames.length).toBeGreaterThan(0);

    const before = layout(section);
    const words = section.textContent;
    const rooms = [...section.querySelectorAll("span")].filter((el) => el.shadowRoot);
    const figures = new Set<string>();
    for (let at = 0; at <= 6_000; at += 50) {
      frame(at);
      expect(layout(section)).toBe(before);
      expect(section.textContent).toBe(words);
      for (const room of rooms.filter((el) => el.isConnected)) {
        const counting = room.shadowRoot!.lastElementChild!;
        figures.add(counting.textContent!);
        expect(counting.getBoundingClientRect().width).toBeLessThanOrEqual(
          room.getBoundingClientRect().width + 0.1
        );
      }
    }
    expect(figures.size).toBeGreaterThan(5);
    expect(frames).toHaveLength(0);
    still.remove();
  });
});
