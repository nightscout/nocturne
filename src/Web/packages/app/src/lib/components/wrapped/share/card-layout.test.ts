import { describe, expect, it, vi } from "vitest";
import {
  WrappedArchetype,
  WrappedGrowthFigure,
  WrappedLandmark,
  WrappedRoute,
  WrappedSlideKind,
  WrappedTraitId,
  WrappedUnit,
  type WrappedCrewPayload,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { CHAPTERS } from "../engine/chapters.js";
import type { ChapterId } from "../engine/chapter-ids.js";
import type { Build, FieldDot } from "../engine/dot-field.svelte.js";
import { mixRgb, type Rgb } from "../engine/field.js";
import { litStars, sensors, waffles, yearRing } from "../formations/formations.js";
import {
  CARD_SIZES,
  FEED,
  INK,
  MUTED_ALPHA,
  PREVIEW,
  STORY,
  drawCard,
  layoutPreviewCard,
  layoutSlideCard,
  layoutSummaryCard,
  markParts,
  skyColourAt,
  type CardCanvas,
  type CardLayout,
  type CardPlot,
  type CardSize,
  type SlideCardInput,
  type SummaryCardInput,
} from "./card-layout.js";
import { cardText, summaryText, yourYear } from "./card-text.svelte.js";

// Numbers are formatted in the viewer's locale; the expectations here are written in en-US.
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

/** A width for text that grows with its length and its size, like a real face. */
const measure = (text: string, font: string) => text.length * Number(font.match(/(\d+)px/)?.[1] ?? 16) * 0.56;

const K = WrappedSlideKind;

const days = Array.from({ length: 300 }, (_, day) => ({
  day,
  date: new Date(Date.UTC(2026, 0, 1 + day)).toISOString().slice(0, 10),
  tirPercent: 50 + (day % 50),
  full: day % 40 === 0,
}));

const dots: FieldDot[] = Array.from({ length: 1200 }, (_, i) => ({
  day: Math.floor(i / 4),
  minute: (i % 4) * 360 + 90,
  mgdl: 60 + ((i * 37) % 200),
}));

const trace = Array.from({ length: 288 }, (_, k) => 100 + Math.sin(k / 20) * 40);
const night = trace.slice(0, 108);

/** One payload per kind, with values a test can look for. */
const PAYLOADS: Partial<Record<WrappedSlideKind, Omit<WrappedSlide, "kind" | "chapter" | "seconds">>> = {
  [K.Cover]: { cover: { chapters: [] } },
  [K.Readings]: { readings: { count: 98_765 } },
  [K.Kit]: { kit: { sensors: 36, sites: 120 } },
  [K.Decisions]: { decisions: { doses: 1_234, meals: 987 } },
  [K.Loop]: { loop: { changes: 54_321, unannounced: 41 } },
  [K.SharedWork]: {
    sharedWork: { nightLoopPercent: 71, dayYouPercent: 64, hourlyLoopShare: Array.from({ length: 24 }, (_, h) => 30 + h) },
  },
  [K.BestDay]: {
    bestDay: { date: "2026-03-14", tirPercent: 100, trace, low: { mgdl: 77, minute: 300 }, high: { mgdl: 171, minute: 800 } },
  },
  [K.LongestRun]: { longestRun: { hours: 52, start: "2026-05-01T08:00:00", end: "2026-05-03T12:00:00", trace, runFrom: 10, runTo: 200 } },
  [K.FullDays]: { fullDays: { count: 8 } },
  [K.BestMonth]: { bestMonth: { month: 9, tirPercent: 82, monthTir: Array.from({ length: 12 }, () => 70) } },
  [K.GoldenHour]: { goldenHour: { hour: 7, tirPercent: 87 } },
  [K.Weekday]: { weekday: { weekday: 6, tirPercent: 83 } },
  [K.TypicalDay]: { typicalDay: { date: "2026-06-02", trace } },
  [K.Archetype]: {
    archetype: {
      archetype: WrappedArchetype.WeekendRider,
      traits: [
        { id: WrappedTraitId.WeekendTir, value: 79 },
        { id: WrappedTraitId.Cv, value: 31 },
      ],
    },
  },
  [K.SteadyMeals]: { steadyMeals: { count: 212, percent: 44.4, curves: [] } },
  [K.PreBolus]: { preBolus: { count: 160, typicalMinutes: 14, percent: 61.2, leadMinutes: [10, 15, 20] } },
  [K.Walks]: { walks: { count: 48, smallerRiseMgdl: 36, percent: 22.5, withWalk: night.slice(0, 37), without: night.slice(0, 37) } },
  [K.Favourite]: { favourite: { value: 5.8, times: 2_345 } },
  [K.NeverSeen]: { neverSeen: { value: 9.7, seen: 61, of: 62 } },
  [K.RepeatedDigits]: { repeatedDigits: { values: [5.5, 6.6, 7.7], labels: [5.5, 6.6, 7.7], counts: [40, 50, 60], times: 150 } },
  [K.DateMatch]: { dateMatch: { count: 6, days: [10, 40], example: { day: 40, value: 10.2 } } },
  [K.ClockMatch]: { clockMatch: { count: 12, matches: [], example: { minute: 750, value: 12.3 } } },
  [K.NoonMidnight]: { noonMidnight: { count: 9, pairs: [], matchedDays: [3, 4] } },
  [K.FiveInARow]: { fiveInARow: { count: 14, runs: [], example: { day: 3, minute: 600, value: 6.2 } } },
  [K.Milestone]: { milestone: { nth: 100_000, at: "2026-08-19T14:35:00", mgdl: 99 } },
  [K.FlattestHour]: { flattestHour: { date: "2026-04-04", startMinute: 180, movedMgdl: 4, trace } },
  [K.CarbNumber]: { carbNumber: { grams: 45, times: 88, amounts: [45, 30, 60] } },
  [K.SignatureBolus]: { signatureBolus: { units: 2.5, times: 70, sizes: [2.5, 3, 1] } },
  [K.Teacup]: { teacup: { units: 14_000, millilitres: 140 } },
  [K.Tower]: { tower: { readings: 98_765, metres: 98.8, landmark: WrappedLandmark.StatueOfLiberty, landmarkMetres: 93 } },
  [K.Steps]: { steps: { total: 3_200_000, km: 2_300, route: WrappedRoute.ParisToRome, routeKm: 1_420, daily: [] } },
  [K.TimeZones]: { timeZones: { count: 3, home: "Europe/London", zones: [], trips: [] } },
  [K.Heartbeats]: { heartbeats: { total: 37_000_000, perReading: 370 } },
  [K.Compression]: { compression: { count: 23 } },
  [K.BestNight]: { bestNight: { date: "2026-02-10", trace: night, tirPercent: 100 } },
  [K.SleptSteady]: { sleptSteady: { hour: 3, asleepFromMinute: 1380, asleepToMinute: 420 } },
  [K.BusyNight]: { busyNight: { date: "2026-07-07", trace: night, changes: [{ minute: 30, up: true }], wakeMgdl: 110 } },
  [K.Growth]: { growth: { figure: WrappedGrowthFigure.TimeInRange, from: 58, to: 70 } },
  [K.ComingBack]: { comingBack: { lows: 120, medianMinutes: 18, recoveries: [12, 18, 30] } },
  [K.Crew]: {
    crew: {
      people: [{ name: "Alex Moreno" }, { name: "Sam Okafor" }, { name: "Priya Shah" }],
      total: 3,
      alerts: 40,
      hero: { name: "Sam Okafor", times: 30, medianSeconds: 45 },
    },
  },
  [K.Lineup]: { lineup: { devices: [{ name: "Dexcom G7" }], since: "2024-02-04" } },
};

const slideOf = (kind: WrappedSlideKind): WrappedSlide => ({ kind, seconds: 7, ...PAYLOADS[kind] }) as WrappedSlide;

const story: WrappedStory = {
  year: 2026,
  final: false,
  unit: WrappedUnit.Mmol,
  hour12: false,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days,
  slides: [slideOf(K.FullDays), slideOf(K.Favourite), slideOf(K.Growth)],
};

/** Dots spread over the box with a few past its edges, as some formations place them. */
const spread: Build = ({ w, h, dots: all }) =>
  all.map((_, i) => (i % 5 === 0 ? null : { x: ((i * 37) % (w + 40)) - 20, y: ((i * 53) % (h + 40)) - 20, r: 2, c: "range", a: 1 }));

const base = {
  size: STORY,
  title: yourYear(2026),
  chapter: "Odd" as const,
  dots,
  days: days.length,
  range: { low: 70, high: 180 },
  measure,
};

/** The card's text, its lines run together as a reader takes them. */
const words = (layout: CardLayout) => layout.lines.map((line) => line.runs.map((r) => r.text).join("")).join(" ");

/** The title, the chapter's hour and the wordmark, which sit outside the card's body. */
const FRAME_LINES = 3;

/** A slide's card at `size`, by the placer that size takes. */
const slideCard = (input: SlideCardInput) => (input.size === PREVIEW ? layoutPreviewCard(input) : layoutSlideCard(input));
const summaryCard = (input: SummaryCardInput) => (input.size === PREVIEW ? layoutPreviewCard(input) : layoutSummaryCard(input));

function expectInsideCard(layout: CardLayout, size: CardSize = STORY) {
  const { w, h, pad, top, bottom } = size;
  expect(layout.size).toBe(size);
  for (const line of layout.lines) {
    const type = Math.max(...line.runs.map((r) => r.size));
    expect(line.x).toBeGreaterThanOrEqual(0);
    expect(line.x + line.width).toBeLessThanOrEqual(w + 0.5);
    expect(line.y - type * 0.8).toBeGreaterThanOrEqual(0);
    expect(line.y).toBeLessThanOrEqual(h);
  }
  for (const line of layout.lines.slice(FRAME_LINES)) {
    const type = Math.max(...line.runs.map((r) => r.size));
    expect(line.y - type * 0.8).toBeGreaterThanOrEqual(top - 0.5);
    expect(line.y).toBeLessThanOrEqual(bottom + 0.5);
    expect(line.x).toBeGreaterThanOrEqual(pad - 0.5);
    expect(line.x + line.width).toBeLessThanOrEqual(w - pad + 0.5);
    if (layout.plot && size === PREVIEW) expect(line.x + line.width).toBeLessThanOrEqual(layout.plot.x + 0.5);
  }
  for (const dot of layout.dots) {
    expect(dot.x).toBeGreaterThanOrEqual(0);
    expect(dot.x).toBeLessThanOrEqual(w);
    expect(dot.y).toBeGreaterThanOrEqual(0);
    expect(dot.y).toBeLessThanOrEqual(h);
    expect(dot.r).toBeGreaterThan(0);
  }
  if (layout.plot) {
    expect(layout.plot.x).toBeGreaterThanOrEqual(pad - 0.5);
    expect(layout.plot.y).toBeGreaterThanOrEqual(top - 0.5);
    expect(layout.plot.x + layout.plot.w).toBeLessThanOrEqual(w - pad + 0.5);
    expect(layout.plot.y + layout.plot.h).toBeLessThanOrEqual(bottom + 0.5);
  }
}

/** Every word of the lead and every figure is on the card, whole and in order. */
function expectEveryWord(layout: CardLayout, text: NonNullable<ReturnType<typeof cardText>>) {
  const flat = (s: string) => s.replace(/\s+/g, " ").trim();
  const body = flat(layout.lines.slice(FRAME_LINES).map((line) => line.runs.map((r) => r.text).join("")).join(" "));
  expect(body).toContain(flat(text.lead));
  for (const figure of text.figures.slice(0, 2)) {
    expect(body).toContain(figure.value);
    if (figure.label) expect(body).toContain(flat(figure.label));
  }
}

const SLIDE_KINDS = Object.values(WrappedSlideKind).filter((kind) => kind !== K.Coda);
const BOXES: CardPlot["box"][] = [
  { w: 342, h: 260 },
  { w: 342, h: 620 },
  { w: 342, h: 90 },
];

describe("slide cards", () => {
  it("has a payload for every kind but the coda", () => {
    for (const kind of SLIDE_KINDS) expect(PAYLOADS[kind], kind).toBeDefined();
  });

  for (const size of CARD_SIZES) {
    describe(`at ${size.w} x ${size.h}`, () => {
      for (const kind of SLIDE_KINDS) {
        it(`lays ${kind} out inside the card, every word whole`, () => {
          const text = cardText(slideOf(kind), story);
          expect(text, kind).not.toBeNull();
          for (const box of BOXES) {
            const layout = slideCard({ ...base, size, text: text!, plot: { build: spread, box } });
            expectInsideCard(layout, size);
            expectEveryWord(layout, text!);
            expect(words(layout)).toContain("Your 2026");
            expect(layout.lines.length).toBeGreaterThan(3);
            expect(layout.dots.length).toBeGreaterThan(100);
          }
          const bare = slideCard({ ...base, size, text: text!, plot: null });
          expectInsideCard(bare, size);
          expectEveryWord(bare, text!);
        });
      }
    });
  }

  it("leaves room for every slide's chart at every size", () => {
    const dropped = (size: CardSize) =>
      SLIDE_KINDS.filter((kind) => {
        const text = cardText(slideOf(kind), story)!;
        return slideCard({ ...base, size, text, plot: { build: spread, box: BOXES[0]! } }).plot === null;
      });
    expect(dropped(STORY)).toEqual([]);
    expect(dropped(FEED)).toEqual([]);
    expect(dropped(PREVIEW)).toEqual([]);
  });

  it("draws the slide's chart in its plot box, larger than on screen", () => {
    const text = cardText(slideOf(K.Readings), story)!;
    const box = { w: 330, h: 330 };
    const layout = layoutSlideCard({ ...base, chapter: "Numbers", text, plot: { build: yearRing(365), box } });
    expectInsideCard(layout);
    const plot = layout.plot!;
    expect(plot.w).toBeGreaterThan(box.w);
    expect(plot.w / plot.h).toBeCloseTo(1);
    const inPlot = layout.dots.filter((d) => d.x >= plot.x && d.x <= plot.x + plot.w && d.y >= plot.y && d.y <= plot.y + plot.h);
    expect(inPlot.length).toBeGreaterThanOrEqual(dots.length * 0.95);
  });

  it("keeps the slide's colours and sends the dots the formation leaves out to the sky", () => {
    const text = cardText(slideOf(K.Decisions), story)!;
    const build = waffles([{ n: 40, c: "insulin" }, { n: 30, c: "carbs" }], 16);
    const layout = layoutSlideCard({ ...base, chapter: "Numbers", text, plot: { build, box: { w: 342, h: 220 } } });
    expect(layout.dots.filter((d) => d.c === "insulin")).toHaveLength(40);
    expect(layout.dots.filter((d) => d.c === "carbs")).toHaveLength(30);
    expect(layout.dots.filter((d) => d.c === "white").length).toBeGreaterThan(1000);
  });

  it("lights stars where the card's sky has them", () => {
    const text = cardText(slideOf(K.Compression), story)!;
    const layout = layoutSlideCard({ ...base, chapter: "Nights", text, plot: { build: litStars(23), box: { w: 342, h: 640 } } });
    expectInsideCard(layout);
    expect(layout.dots.filter((d) => d.c === "accent").length).toBeGreaterThanOrEqual(23);
  });

  it("scales a formation drawn in a small box, such as the sensors", () => {
    const text = cardText(slideOf(K.Kit), story)!;
    const layout = layoutSlideCard({ ...base, chapter: "Numbers", text, plot: { build: sensors(36), box: { w: 342, h: 300 } } });
    expectInsideCard(layout);
  });

  it.each(CARD_SIZES.map((size) => [`${size.w} x ${size.h}`, size] as const))("keeps a long lead and long labels off the wordmark at %s", (_, size) => {
    const long = "This lead runs on and on as a long translation might, with many words in it that all need room ".repeat(4);
    const label = "A label under the figure that also runs on for a long while as a translation might ".repeat(3);
    const text = {
      lead: `${long}and ends here.`,
      marks: ["ends here"],
      figures: [
        { value: "98,765", label },
        { value: "54,321", label },
      ],
      figureFirst: false,
    };
    for (const box of BOXES) {
      const layout = slideCard({ ...base, size, text, plot: { build: spread, box } });
      expectInsideCard(layout, size);
      expect(words(layout)).toContain("and ends here.");
    }
  });

  it("shrinks a word wider than the card until it fits", () => {
    const text = { lead: `Supercalifragilistic${"x".repeat(60)} is one word.`, marks: [], figures: [], figureFirst: false };
    expectInsideCard(layoutSlideCard({ ...base, text, plot: null }));
  });

  it("gives the image's words in reading order, without the frame", () => {
    const layout = layoutSlideCard({ ...base, text: cardText(slideOf(K.Kit), story)!, plot: null });
    expect(layout.text).toBe("Your 2026. You changed 36 sensors and 120 sites.");
    expect(layout.text).not.toContain("Nocturne");
  });

  it("sets the slide's emphasis in the accent", () => {
    const text = cardText(slideOf(K.Kit), story)!;
    const layout = layoutSlideCard({ ...base, text, plot: null });
    const accent = layout.lines
      .flatMap((l) => l.runs)
      .filter((r) => r.tone === "accent")
      .map((r) => r.text.trim())
      .join(" ");
    expect(accent).toContain("36 sensors");
    expect(accent).toContain("120 sites");
  });

  it("leaves the sites off the kit card when none were changed, as the slide does", () => {
    const text = cardText({ kind: K.Kit, seconds: 7, kit: { sensors: 12, sites: 0 } } as WrappedSlide, story)!;
    expect(text.lead).toBe("You changed 12 sensors.");
    expect(text.marks).toEqual(["12 sensors"]);
  });

  it("counts one sensor and one site in the singular", () => {
    const text = cardText({ kind: K.Kit, seconds: 7, kit: { sensors: 1, sites: 1 } } as WrappedSlide, story)!;
    expect(text.lead).toBe("You changed 1 sensor and 1 site.");
  });

  it("gives the repeated digits their unit once, after the list", () => {
    const text = cardText(slideOf(K.RepeatedDigits), story)!;
    expect(text.lead).toBe("5.5, 6.6, and 7.7 mmol/L came up 150 times.");
    expect(text.marks).toEqual(["5.5, 6.6, and 7.7"]);
  });

  it.each([
    [K.SharedWork, "You and your loop shared the work.", "shared the work"],
    [K.NeverSeen, "In range, your glucose hit every number but one.", "but one"],
    [K.SleptSteady, "Your steadiest hour of the year was one you slept through.", "slept through"],
  ])("takes the %s card's emphasis from the span its lead marks", (kind, lead, mark) => {
    const text = cardText(slideOf(kind), story)!;
    expect(text.lead).toBe(lead);
    expect(text.marks).toEqual([mark]);

    const layout = layoutSlideCard({ ...base, text, plot: null });
    const accent = layout.lines
      .flatMap((l) => l.runs)
      .filter((r) => r.tone === "accent")
      .map((r) => r.text.trim())
      .join(" ");
    expect(accent).toBe(mark);
    expect(words(layout)).not.toContain("*");
  });
});

describe("the coda's card", () => {
  const coda: WrappedSlide = {
    kind: K.Coda,
    coda: { archetype: WrappedArchetype.SteadyHand, tirPercent: 73, readings: 98_765, headlines: [K.FullDays, K.Favourite, K.Growth] },
  };

  it.each(CARD_SIZES.map((size) => [`${size.w} x ${size.h}`, size] as const))("lays the summary out inside %s", (_, size) => {
    const summary = summaryText(coda.coda!, story);
    for (const box of BOXES) {
      const layout = summaryCard({ ...base, size, chapter: "Coda", summary, plot: { build: yearRing(365, 0.9), box } });
      expectInsideCard(layout, size);
      expect(layout.plot).not.toBeNull();
      expect(words(layout)).toContain("The Steady Hand");
      for (const fact of summary.facts) expect(words(layout)).toContain(fact.value);
    }
    expectInsideCard(summaryCard({ ...base, size, chapter: "Coda", summary, plot: null }), size);
  });

  it.each(CARD_SIZES.map((size) => [`${size.w} x ${size.h}`, size] as const))("keeps five facts with long labels off the wordmark at %s", (_, size) => {
    const label = "A headline label that runs on for a long while as a translation might";
    const summary = { ...summaryText(coda.coda!, story) };
    summary.facts = Array.from({ length: 5 }, (_, i) => ({ value: `${98_765 + i}`, label }));
    for (const plot of [{ build: yearRing(365, 0.9), box: { w: 330, h: 330 } }, null]) {
      const layout = summaryCard({ ...base, size, chapter: "Coda", summary, plot });
      expectInsideCard(layout, size);
      for (const fact of summary.facts) expect(words(layout)).toContain(fact.value);
    }
  });

  it("sets the preview's ring to the right of the words", () => {
    const summary = summaryText(coda.coda!, story);
    const layout = layoutPreviewCard({ ...base, size: PREVIEW, chapter: "Coda", summary, plot: { build: yearRing(365, 0.9), box: { w: 330, h: 330 } } });
    const right = Math.max(...layout.lines.slice(FRAME_LINES).map((l) => l.x + l.width));
    expect(layout.plot!.x).toBeGreaterThanOrEqual(right);
    expect(layout.plot!.w / layout.plot!.h).toBeCloseTo(1);
  });

  it("names the archetype and the headline facts", () => {
    const text = words(layoutSummaryCard({ ...base, chapter: "Coda", summary: summaryText(coda.coda!, story), plot: null }));
    expect(text).toContain("The Steady Hand");
    expect(text).toContain("98,765");
    expect(text).toContain("58% to 70%");
  });

  it("leaves the year's time in range off", () => {
    const text = words(layoutSummaryCard({ ...base, chapter: "Coda", summary: summaryText(coda.coda!, story), plot: null }));
    expect(text).not.toContain("73%");
  });
});

/**
 * The glucose figures a card must leave off, as each unit shows them: the meal cards' rise after a
 * walk (36 mg/dL), the milestone reading (99), the flattest hour's movement (4) and the busy
 * night's wake reading (110). In mg/dL the flattest hour's 4 is left to the unit check, as its
 * date holds a 4.
 */
const UNITS = [
  {
    unit: WrappedUnit.Mmol,
    meals: "2.0",
    hidden: [
      [K.Milestone, "5.5"],
      [K.FlattestHour, "0.2"],
      [K.BusyNight, "6.1"],
    ],
  },
  {
    unit: WrappedUnit.Mgdl,
    meals: "36",
    hidden: [
      [K.Milestone, "99"],
      [K.BusyNight, "110"],
    ],
  },
] as const;

describe.each(UNITS)("what a card may show, in $unit", ({ unit, meals, hidden }) => {
  const inUnit: WrappedStory = { ...story, unit };
  const cardWords = (kind: WrappedSlideKind) =>
    words(layoutSlideCard({ ...base, text: cardText(slideOf(kind), inUnit)!, plot: { build: spread, box: BOXES[0]! } }));

  it("counts the crew and names nobody", () => {
    const text = cardWords(K.Crew);
    expect(text).toContain("3 people");
    for (const name of ["Alex", "Moreno", "Sam", "Okafor", "Priya", "Shah"]) expect(text).not.toContain(name);
  });

  it("never counts fewer people than the names it holds", () => {
    const crew = { ...PAYLOADS[K.Crew]!.crew, total: 0 } as WrappedCrewPayload;
    const text = words(layoutSlideCard({ ...base, text: cardText({ kind: K.Crew, crew } as WrappedSlide, inUnit)!, plot: null }));
    expect(text).toContain("3 people");
  });

  it("counts everyone who followed, past the names the story holds", () => {
    const crew = { ...PAYLOADS[K.Crew]!.crew, total: 12 } as WrappedCrewPayload;
    const text = words(layoutSlideCard({ ...base, text: cardText({ kind: K.Crew, crew } as WrappedSlide, inUnit)!, plot: null }));
    expect(text).toContain("12 people");
  });

  it("shows no glucose figure on the meal cards", () => {
    for (const kind of [K.SteadyMeals, K.PreBolus, K.Walks]) {
      const text = cardWords(kind);
      expect(text, kind).not.toMatch(/mmol\/L|mg\/dL/);
      expect(text, kind).not.toContain(meals);
    }
  });

  it("shows no glucose figure where the slide's fact is not one", () => {
    const facts: (readonly [WrappedSlideKind, string])[] = [
      ...hidden,
      [K.Archetype, "79"],
      [K.GoldenHour, "87"],
      [K.Weekday, "83"],
    ];
    for (const kind of [K.FlattestHour, ...facts.map(([k]) => k)]) {
      expect(cardWords(kind), kind).not.toMatch(/mmol\/L|mg\/dL/);
    }
    for (const [kind, figure] of facts) expect(cardWords(kind), kind).not.toContain(figure);
  });

  it("shows the change on the growth card, the slide's fact", () => {
    expect(cardWords(K.Growth)).toContain("58% to 70%");
  });
});

describe("the figures a card shows", () => {
  const cardWords = (kind: WrappedSlideKind) =>
    words(layoutSlideCard({ ...base, text: cardText(slideOf(kind), story)!, plot: { build: spread, box: BOXES[0]! } }));

  it("shows the glucose value on the favorite number card, with its unit", () => {
    expect(cardWords(K.Favourite)).toContain("5.8 mmol/L");
  });
});

/** WCAG 2 relative luminance and contrast ratio. */
const luminance = ([r, g, b]: Rgb) => {
  const lin = (c: number) => (c / 255 <= 0.03928 ? c / 255 / 12.92 : ((c / 255 + 0.055) / 1.055) ** 2.4);
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
};
const contrast = (a: Rgb, b: Rgb) => {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
};
const hexRgb = (hex: string): Rgb => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16)) as Rgb;

/**
 * Each run's lowest contrast against the sky behind it, sampled over the box its glyphs fill. The
 * accent is the chapter's, as the story sets it on the element the card reads its paints from.
 */
function runContrasts(layout: CardLayout, chapter: ChapterId, size: CardSize) {
  const accent = hexRgb(CHAPTERS[chapter].accent);
  const out: { ratio: number; need: number; text: string }[] = [];
  for (const line of layout.lines) {
    let x0 = line.x;
    for (const run of line.runs) {
      let ratio = Infinity;
      for (let x = x0; x <= x0 + run.width; x += 12) {
        for (let y = line.y - run.size * 0.8; y <= line.y; y += 6) {
          const sky = skyColourAt(chapter, size, x, y);
          const ink = run.tone === "accent" ? accent : run.tone === "muted" ? mixRgb(sky, INK, MUTED_ALPHA) : INK;
          ratio = Math.min(ratio, contrast(ink, sky));
        }
      }
      out.push({ ratio, need: run.size >= 56 ? 3 : 4.5, text: run.text });
      x0 += run.width;
    }
  }
  return out;
}

describe("contrast on every chapter's sky", () => {
  const chapters = Object.keys(CHAPTERS) as ChapterId[];
  const kinds = [K.Kit, K.BestDay, K.SharedWork, K.Archetype, K.ComingBack, K.Crew];

  const cases = chapters.flatMap((chapter) => CARD_SIZES.map((size) => [chapter, `${size.w} x ${size.h}`, size] as const));

  it.each(cases)("keeps every run on %s legible at %s, the wordmark too", (chapter, _, size) => {
    const layouts = kinds.map((kind) =>
      slideCard({ ...base, size, chapter, text: cardText(slideOf(kind), story)!, plot: { build: spread, box: BOXES[0]! } }),
    );
    layouts.push(
      summaryCard({
        ...base,
        size,
        chapter,
        summary: summaryText({ archetype: WrappedArchetype.SteadyHand, readings: 98_765, headlines: [K.FullDays, K.Growth] }, story),
        plot: null,
      }),
    );
    for (const layout of layouts) {
      expect(layout.lines.some((l) => l.runs.some((r) => r.text === "Nocturne"))).toBe(true);
      for (const { ratio, need, text } of runContrasts(layout, chapter, size)) {
        expect(ratio, `${chapter}: "${text}"`).toBeGreaterThanOrEqual(need);
      }
    }
  });

  it("darkens a light chapter's sky with the scrim and leaves full night alone", () => {
    expect(luminance(skyColourAt("Coda", STORY, 0, 0))).toBeLessThan(luminance(hexRgb(CHAPTERS.Coda.sky.top)));
    expect(skyColourAt("Nights", STORY, 0, 0)).toEqual(hexRgb(CHAPTERS.Nights.sky.top));
  });
});

describe("markParts", () => {
  it("splits the lead around each mark in order", () => {
    expect(markParts("You changed 3 sensors and 9 sites.", ["3 sensors", "9 sites"])).toEqual([
      { text: "You changed ", accent: false },
      { text: "3 sensors", accent: true },
      { text: " and ", accent: false },
      { text: "9 sites", accent: true },
      { text: ".", accent: false },
    ]);
  });

  it("leaves out a mark the lead does not hold", () => {
    expect(markParts("Hello.", ["absent"])).toEqual([{ text: "Hello.", accent: false }]);
  });
});

describe("drawCard", () => {
  it("paints the sky, every dot and every run", () => {
    const calls = { arc: 0, fillText: [] as string[], fillRect: 0 };
    const gradient = { addColorStop: () => {} };
    const g = {
      fillStyle: "",
      globalAlpha: 1,
      font: "",
      textBaseline: "alphabetic",
      textAlign: "left",
      fillRect: () => void calls.fillRect++,
      beginPath: () => {},
      arc: () => void calls.arc++,
      fill: () => {},
      fillText: (text: string) => void calls.fillText.push(text),
      createLinearGradient: () => gradient,
      createRadialGradient: () => gradient,
      save: () => {},
      restore: () => {},
      translate: () => {},
      scale: () => {},
    } as unknown as CardCanvas;
    const layout = layoutSlideCard({
      ...base,
      text: cardText(slideOf(K.Readings), story)!,
      plot: { build: yearRing(365), box: { w: 330, h: 330 } },
    });
    const white: [number, number, number] = [255, 255, 255];
    const paints = {
      vlow: white,
      low: white,
      range: white,
      high: white,
      vhigh: white,
      insulin: white,
      carbs: white,
      basal: white,
      accent: white,
      white,
      gold: white,
    };

    drawCard(g, layout, paints);

    // The odd hours are full night: the gradient and the glow, no scrim.
    expect(calls.fillRect).toBe(2);
    expect(calls.arc).toBe(layout.dots.length);
    expect(calls.fillText).toEqual(layout.lines.flatMap((l) => l.runs.map((r) => r.text)));
    expect(calls.fillText).toContain("Nocturne");

    calls.fillRect = 0;
    drawCard(g, { ...layout, chapter: "Coda" }, paints);
    expect(calls.fillRect).toBe(3);
  });
});
