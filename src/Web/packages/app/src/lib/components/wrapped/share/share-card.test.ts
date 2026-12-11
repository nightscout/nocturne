import { describe, expect, it, vi } from "vitest";
import {
  WrappedArchetype,
  WrappedGrowthFigure,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import {
  Registry,
  type Build,
  type BuildContext,
  type FieldDot,
} from "../engine/dot-field.svelte.js";
import type { SlideEntry } from "../engine/story.js";
import { calendar, waffle100 } from "../formations/formations.js";
import { FEED, PREVIEW, STORY } from "./card-layout.js";
import { layoutFor, plotOf } from "./share-card.js";

// Numbers are formatted in the viewer's locale; the expectations here are written in en-US.
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

const K = WrappedSlideKind;

const measure = (text: string, font: string) =>
  text.length * Number(font.match(/(\d+)px/)?.[1] ?? 16) * 0.56;

const days = Array.from({ length: 120 }, (_, day) => ({
  day,
  date: new Date(Date.UTC(2026, 0, 1 + day)).toISOString().slice(0, 10),
  tirPercent: 70,
  full: day % 7 === 0,
}));

const dots: FieldDot[] = Array.from({ length: 480 }, (_, i) => ({
  day: Math.floor(i / 4),
  minute: (i % 4) * 360 + 90,
  mgdl: 70 + ((i * 13) % 150),
}));

const story: WrappedStory = {
  year: 2026,
  final: false,
  unit: WrappedUnit.Mmol,
  hour12: false,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days,
  dots,
  slides: [],
};

const entryOf = (slide: Partial<WrappedSlide>): SlideEntry<WrappedSlide> => ({
  type: "slide",
  chapter: "Numbers",
  seconds: 7,
  slide: { seconds: 7, ...slide } as WrappedSlide,
});

/** An element with the on-screen size a slide's chart box has. */
const box = (width: number, height: number) =>
  ({
    getBoundingClientRect: () => ({ width, height }),
    closest: () => null,
  }) as unknown as HTMLElement;

const lone: Build = ({ dots: all }) =>
  all.map((_, i) => ({ x: i % 10, y: Math.floor(i / 10), r: 2, c: "range", a: 1 }));

function registered(entry: SlideEntry<WrappedSlide>, build: Build, el = box(320, 240)) {
  const registry = new Registry();
  registry.add({ el, slide: entry, build });
  return registry;
}

/** What a build places, so two builds can be compared by their output. */
const placed = (build: Build) => {
  const ctx: BuildContext = {
    w: 300,
    h: 200,
    dots,
    days: days.length,
    range: { low: 70, high: 180 },
    skyAt: () => ({ x: 0, y: 0 }),
  };
  return build(ctx);
};

describe("plotOf", () => {
  const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });

  it("takes the formation the slide registered and the size of its box", () => {
    const plot = plotOf(kit, story, registered(kit, lone, box(320, 240)));

    expect(plot?.build).toBe(lone);
    expect(plot?.box).toEqual({ w: 320, h: 240 });
  });

  it("has no chart for a slide that registered none", () => {
    expect(plotOf(kit, story, new Registry())).toBeNull();
  });

  it("has no chart for a box with no size, as a hidden slide has", () => {
    expect(plotOf(kit, story, registered(kit, lone, box(0, 240)))).toBeNull();
    expect(plotOf(kit, story, registered(kit, lone, box(320, 0)))).toBeNull();
  });

  it("takes another slide's formation for nothing", () => {
    const other = entryOf({ kind: K.Kit, kit: { sensors: 1, sites: 1 } });
    expect(plotOf(kit, story, registered(other, lone))).toBeNull();
  });

  it("draws the full days' calendar, not the skyline the slide hands its dots to", () => {
    const fullDays = entryOf({ kind: K.FullDays, fullDays: { count: 18 } });
    const plot = plotOf(fullDays, story, registered(fullDays, lone));

    expect(plot?.build).not.toBe(lone);
    expect(placed(plot!.build)).toEqual(placed(calendar(days)));
  });

  it("draws the growth waffle's later period, whichever the slide shows when the person shares", () => {
    const growth = entryOf({
      kind: K.Growth,
      growth: { figure: WrappedGrowthFigure.TimeInRange, from: 58, to: 70 },
    });
    const plot = plotOf(growth, story, registered(growth, waffle100(58, "range")));

    expect(placed(plot!.build)).toEqual(placed(waffle100(70, "range")));
    expect(placed(plot!.build)).not.toEqual(placed(waffle100(58, "range")));
  });
});

describe("layoutFor", () => {
  it("lays out a slide's card in its chapter, with its chart", () => {
    const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });
    const layout = layoutFor(kit, story, measure, STORY, registered(kit, lone));

    expect(layout?.chapter).toBe("Numbers");
    expect(layout?.plot).not.toBeNull();
    expect(layout?.text).toBe("Your 2026. You changed 36 sensors and 120 sites.");
  });

  it("lays out the words alone when the slide has no chart", () => {
    const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });
    const layout = layoutFor(kit, story, measure, STORY, new Registry());

    expect(layout?.plot).toBeNull();
    expect(layout?.lines.length).toBeGreaterThan(0);
  });

  it("lays out the coda's summary", () => {
    const coda = entryOf({
      kind: K.Coda,
      coda: { archetype: WrappedArchetype.SteadyHand, readings: 98_765, headlines: [] },
    });
    const layout = layoutFor(coda, story, measure, STORY, new Registry());

    expect(layout?.text).toContain("Readings");
    expect(layout?.text).toContain("98,765");
  });

  it("lays out the coda's summary when it has no payload", () => {
    expect(
      layoutFor(entryOf({ kind: K.Coda }), story, measure, STORY, new Registry())
    ).not.toBeNull();
  });

  it("has no card for a slide with no payload, or of a kind it does not know", () => {
    expect(
      layoutFor(entryOf({ kind: K.Readings }), story, measure, STORY, new Registry())
    ).toBeNull();
    expect(
      layoutFor(
        entryOf({ kind: "Unknown" as WrappedSlideKind }),
        story,
        measure,
        STORY,
        new Registry()
      )
    ).toBeNull();
  });

  it("lays out every size, the preview with its words and chart side by side", () => {
    const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });
    for (const size of [STORY, FEED, PREVIEW]) {
      const layout = layoutFor(kit, story, measure, size, registered(kit, lone));
      expect(layout?.size).toBe(size);
      expect(layout?.text).toBe("Your 2026. You changed 36 sensors and 120 sites.");
    }
    const wide = layoutFor(kit, story, measure, PREVIEW, registered(kit, lone))!;
    const body = wide.lines.slice(3);
    expect(Math.max(...body.map((l) => l.x + l.width))).toBeLessThanOrEqual(wide.plot!.x);

    const coda = entryOf({
      kind: K.Coda,
      coda: { archetype: WrappedArchetype.SteadyHand, readings: 98_765, headlines: [] },
    });
    const summary = layoutFor(coda, story, measure, PREVIEW, registered(coda, lone))!;
    expect(summary.text).toContain("98,765");
    expect(summary.plot!.x).toBeGreaterThan(PREVIEW.w / 2);
  });
});

describe("layoutFor a public link's images", () => {
  const people = [{ name: "Alex Example" }, { name: "Sam Sample" }];
  const shownCrew = entryOf({
    kind: K.Crew,
    crew: { people, total: 2, alerts: 4, hero: { name: "Alex Example" } },
  });
  const publishedCrew = {
    ...shownCrew.slide,
    crew: { people: [], total: 2, alerts: 4 },
  } as WrappedSlide;
  const publishedStory: WrappedStory = { ...story, slides: [publishedCrew] };

  it("draws a crew card from the published slide: counts only, no name and no chart built from the names", () => {
    for (const size of [FEED, PREVIEW]) {
      const layout = layoutFor(shownCrew, story, measure, size, registered(shownCrew, lone), {
        slide: publishedCrew,
        story: publishedStory,
      })!;

      expect(layout.text).toContain("2 people followed along");
      for (const { name } of people) expect(JSON.stringify(layout)).not.toContain(name);
      expect(layout.plot).toBeNull();
    }
  });

  it("keeps the chart on screen when the published slide is the one shown", () => {
    const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });
    const published = { slide: { ...kit.slide }, story: { ...story, slides: [kit.slide] } };
    expect(
      layoutFor(kit, story, measure, FEED, registered(kit, lone), published)?.plot
    ).not.toBeNull();
  });

  it("takes the published story's dots and days, not the ones on screen", () => {
    const kit = entryOf({ kind: K.Kit, kit: { sensors: 36, sites: 120 } });
    const published = { slide: kit.slide, story: { ...story, year: 2025, dots: [], days: [] } };
    const layout = layoutFor(kit, story, measure, FEED, registered(kit, lone), published)!;

    const shown = layoutFor(kit, story, measure, FEED, registered(kit, lone))!;

    expect(layout.text).toBe("Your 2025. You changed 36 sensors and 120 sites.");
    expect(layout.dots.length).toBeLessThan(shown.dots.length);
  });
});
