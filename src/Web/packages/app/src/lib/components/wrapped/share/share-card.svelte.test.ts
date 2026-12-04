import { render } from "vitest-browser-svelte";
import { describe, expect, it, vi } from "vitest";
import { WrappedSlideKind, WrappedUnit, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import type { SlideEntry } from "../engine/story.js";
import { FEED, STORY, type CardLayout } from "./card-layout.js";
import { layoutFor } from "./share-card.js";
import SlideOnScreen from "../slides/SlideOnScreen.test.svelte";

// Numbers are formatted in the viewer's locale; the expectations here are written in en-US.
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

const night = Array.from({ length: 108 }, (_, k) => 100 + Math.sin(k / 9) * 20);

const story: WrappedStory = {
  year: 2026,
  final: false,
  unit: WrappedUnit.Mgdl,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [],
  dots: Array.from({ length: 400 }, (_, i) => ({ day: Math.floor(i / 4), minute: (i % 4) * 360, mgdl: 90 + (i % 60) })),
  slides: [],
};

const entryOf = (slide: Partial<WrappedSlide>): SlideEntry<WrappedSlide> => ({
  type: "slide",
  chapter: "Nights",
  seconds: 7,
  slide: { seconds: 7, ...slide } as WrappedSlide,
});

const bestNight = entryOf({ kind: WrappedSlideKind.BestNight, bestNight: { date: "2026-02-20", trace: night, tirPercent: 100 } });

const canvas = document.createElement("canvas").getContext("2d")!;
const measure = (text: string, font: string) => {
  canvas.font = font;
  return canvas.measureText(text).width;
};

const linesOf = (layout: CardLayout) => layout.lines.map((line) => line.runs.map((r) => r.text).join("").trim());

describe("a share card read from the slide on screen", () => {
  it.each([STORY, FEED].map((size) => [size.id, size] as const))(
    "carries the best night's caption and its axis on the %s card",
    async (_, size) => {
      const screen = render(SlideOnScreen, { entry: bestNight, story });
      const caption = screen.getByText("From 10 PM to 7 AM, glucose was in range 100% of the time.");
      await expect.element(caption).toBeVisible();
      await document.fonts.ready;

      const layout = layoutFor(bestNight, story, measure, size)!;

      expect(layout.text).toBe(
        "Your 2026. Your best night was Friday, February 20. From 10 PM to 7 AM, glucose was in range 100% of the time.",
      );
      expect(layout.plot).not.toBeNull();
      const lines = linesOf(layout);
      for (const tick of ["10 PM", "2 AM", "7 AM"]) expect(lines, tick).toContain(tick);
      // The axis sits under the chart, as on the slide; the caption under the axis.
      const axis = layout.lines.find((l) => l.runs[0]?.text === "2 AM")!;
      expect(axis.y).toBeGreaterThan(layout.plot!.y + layout.plot!.h);
      const captionLine = layout.lines.find((l) => l.runs.some((r) => r.text.startsWith("From 10 PM")))!;
      expect(captionLine.y).toBeGreaterThan(axis.y);
      await screen.unmount();
    },
  );

  it("carries the note of a slide with no chart, and not the line that names a person", async () => {
    const crew = entryOf({
      kind: WrappedSlideKind.Crew,
      crew: { people: [{ name: "Alex Example" }], total: 1, alerts: 12, hero: { name: "Alex Example", times: 9, medianSeconds: 40 } },
    });
    const screen = render(SlideOnScreen, { entry: crew, story });
    await expect.element(screen.getByText("Your alerts got an answer 12 times.", { exact: false })).toBeVisible();

    const layout = layoutFor(crew, story, measure, STORY)!;
    expect(layout.plot).toBeNull();
    expect(layout.text).toContain("Your alerts got an answer 12 times. You did not do this alone.");
    expect(JSON.stringify(layout)).not.toContain("Alex");
    await screen.unmount();
  });
});
