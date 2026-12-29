import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import {
  WrappedArchetype,
  WrappedGrowthFigure,
  WrappedSlideKind,
  WrappedTraitId,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { lowestContrast, wordsOn } from "#lib/test-utils/painted-contrast.js";
import PublicStory from "../public/PublicStory.svelte";
import OwnerLastPage from "./OwnerLastPage.test.svelte";
import montserrat from "../../../../../static/fonts/Montserrat-VariableFont_wght.ttf?url";
import { PAYLOADS, night, trace } from "./slide-payloads.fixtures.js";

vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

const K = WrappedSlideKind;

// The app serves its brand face from a path the test server does not have.
beforeAll(async () => {
  const face = new FontFace("Montserrat", `url(${montserrat})`, { weight: "100 900" });
  document.fonts.add(await face.load());
});

const histogram = (from: number, to: number) => ({
  histogramFrom: from,
  histogramStep: 0.1,
  counts: Array.from({ length: Math.round((to - from) * 10) + 1 }, (_, i) => 90 - Math.abs(40 - i)),
});

/** The payloads, with the most words and the largest numbers a full year gives. */
const FULLEST: Partial<Record<WrappedSlideKind, Partial<WrappedSlide>>> = {
  [K.Readings]: { readings: { count: 105_120 } },
  [K.Decisions]: { decisions: { doses: 21_900, meals: 10_950 } },
  [K.Loop]: { loop: { changes: 105_120, unannounced: 1_095 } },
  [K.LongestRun]: {
    longestRun: { ...PAYLOADS[K.LongestRun]!.longestRun, hours: 8_760 },
  },
  [K.SteadyMeals]: {
    steadyMeals: { count: 10_950, percent: 88.8, curves: Array.from({ length: 12 }, () => night) },
  },
  [K.Archetype]: {
    archetype: {
      archetype: WrappedArchetype.WeekendRider,
      traits: [
        { id: WrappedTraitId.WeekendTir, value: 79 },
        { id: WrappedTraitId.Cv, value: 31 },
        { id: WrappedTraitId.WeekendTir, value: 79 },
      ].map((trait, i) => (i === 2 ? { id: Object.values(WrappedTraitId)[0]!, value: 7 } : trait)),
    },
  },
  [K.Favourite]: { favourite: { value: 5.8, times: 2_345, ...histogram(2.2, 16.6) } },
  [K.NeverSeen]: { neverSeen: { value: 9.7, seen: 61, of: 62, ...histogram(3.9, 10) } },
  [K.RepeatedDigits]: {
    repeatedDigits: {
      values: [2.2, 3.3, 4.4, 5.5, 6.6, 7.7, 8.8, 9.9],
      labels: [5.5, 6.6, 7.7, 8.8, 9.9],
      times: 10_289,
      ...histogram(2.2, 11),
    },
  },
  [K.TimeZones]: {
    timeZones: {
      count: 4,
      home: "Europe/London",
      zones: ["Europe/London", "America/New_York", "Asia/Tokyo", "Australia/Sydney"].map(
        (zone) => ({ zone })
      ),
      trips: [],
    },
  },
  [K.Compression]: { compression: { count: 1_095 } },
  // Labels at both ends of the day, where they have the least room.
  [K.BestDay]: {
    bestDay: {
      ...PAYLOADS[K.BestDay]!.bestDay,
      low: { mgdl: 77, minute: 30 },
      high: { mgdl: 171, minute: 1_410 },
    },
  },
  [K.Lineup]: {
    lineup: {
      devices: [
        "Dexcom G7",
        "Omnipod DASH",
        "Trio",
        "Contour Next One",
        "Garmin Venu 3",
        "FreeStyle Libre 3",
        "Medtronic 780G",
        "Apple Health",
      ].map((name) => ({ name })),
      since: "2024-02-04",
    },
  },
  [K.Coda]: {
    coda: {
      archetype: WrappedArchetype.WeekendRider,
      readings: 105_120,
      tirPercent: 100,
      headlines: [K.Growth, K.Favourite, K.Steps],
    },
  },
};

/** The chapters in the story's order, each with its slides. */
const CHAPTERS: [string, WrappedSlideKind[]][] = [
  ["Cover", [K.Cover]],
  ["Numbers", [K.Readings, K.Kit, K.Decisions, K.Loop, K.SharedWork]],
  ["Moments", [K.BestDay, K.LongestRun, K.FullDays, K.BestMonth]],
  ["Rhythm", [K.GoldenHour, K.Weekday, K.TypicalDay, K.Archetype]],
  ["Meals", [K.SteadyMeals, K.PreBolus, K.Walks]],
  [
    "Odd",
    [
      K.Favourite,
      K.NeverSeen,
      K.RepeatedDigits,
      K.DateMatch,
      K.ClockMatch,
      K.NoonMidnight,
      K.FiveInARow,
      K.Milestone,
      K.FlattestHour,
      K.CarbNumber,
      K.SignatureBolus,
      K.Teacup,
      K.Tower,
      K.Steps,
      K.TimeZones,
      K.Heartbeats,
    ],
  ],
  ["Nights", [K.Compression, K.BestNight, K.SleptSteady, K.BusyNight]],
  ["Growth", [K.Growth]],
  ["Back", [K.ComingBack]],
  ["Crew", [K.Crew, K.Lineup]],
  ["Coda", [K.Coda]],
];

const story: WrappedStory = {
  year: 2026,
  unit: WrappedUnit.Mmol,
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
    mgdl: trace[(i * 37) % trace.length]!,
  })),
  slides: CHAPTERS.flatMap(([chapter, kinds]) =>
    kinds.map((kind) => ({ kind, chapter, seconds: 600, ...PAYLOADS[kind], ...FULLEST[kind] }))
  ) as WrappedSlide[],
};

const mgdlCounts = (from: number, to: number) => ({
  histogramFrom: from,
  histogramStep: 1,
  counts: Array.from({ length: to - from + 1 }, (_, i) => 200 - Math.abs(60 - i)),
});
const MGDL: Partial<Record<WrappedSlideKind, Partial<WrappedSlide>>> = {
  [K.Favourite]: { favourite: { value: 114, times: 2_345, ...mgdlCounts(40, 300) } },
  [K.NeverSeen]: { neverSeen: { value: 175, seen: 110, of: 111, ...mgdlCounts(70, 180) } },
  [K.RepeatedDigits]: {
    repeatedDigits: {
      values: [88, 99, 101, 111, 121, 131, 141],
      labels: [99, 101, 111, 121, 131],
      times: 10_289,
      ...mgdlCounts(54, 200),
    },
  },
  [K.ClockMatch]: {
    clockMatch: { count: 12, matches: [], example: { minute: 754, value: 154 } },
  },
};
const inMgdl: WrappedStory = {
  ...story,
  unit: WrappedUnit.Mgdl,
  slides: story.slides!.map((slide) => ({ ...slide, ...MGDL[slide.kind!] })),
};

interface Words {
  text: string;
  el: Element;
  box: DOMRect;
}

/** Each line of words on the slide, with the box of its letters rather than of its line. */
function wordsOf(slide: Element): Words[] {
  const out: Words[] = [];
  const walker = document.createTreeWalker(slide, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.textContent!.trim();
    const parent = node.parentElement!;
    if (!text || parent.closest(".sr-only")) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    const size = parseFloat(getComputedStyle(parent).fontSize);
    for (const { x, y, width, height } of range.getClientRects()) {
      if (width === 0) continue;
      const letters = parent.closest("svg") ? height : Math.min(height, size * 0.8);
      out.push({
        text,
        el: parent,
        box: new DOMRect(x, y + (height - letters) / 2, width, letters),
      });
    }
  }
  return out;
}

const overlap = (a: DOMRect, b: DOMRect) =>
  Math.min(a.right, b.right) - Math.max(a.left, b.left) > 1 &&
  Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 1;

/** What of the slide does not fit: words off the screen, under the top bar or over other words. */
function misfits(slide: Element): string[] {
  const words = wordsOf(slide);
  const bar = document.querySelector("header")!.getBoundingClientRect().bottom;
  const out: string[] = [];
  const say = ({ text, box }: Words) =>
    `"${text.replace(/\s+/g, " ").slice(0, 30)}" at ${[box.left, box.top, box.right, box.bottom].map(Math.round).join(" ")}`;
  for (const w of words) {
    if (w.box.left < 0 || w.box.right > innerWidth || w.box.bottom > innerHeight)
      out.push(`off the screen: ${say(w)}`);
    if (w.box.top < bar - 1) out.push(`under the top bar: ${say(w)}`);
  }
  words.forEach((a, i) =>
    words.slice(i + 1).forEach((b) => {
      if (overlap(a.box, b.box)) out.push(`over each other: ${say(a)} and ${say(b)}`);
    })
  );
  for (const el of slide.querySelectorAll("a, button")) {
    const box = el.getBoundingClientRect();
    if (box.bottom > innerHeight || box.top < bar) out.push(`button: ${el.textContent!.trim()}`);
  }
  for (const el of slide.querySelectorAll(".plot, .card-ring")) {
    const box = el.getBoundingClientRect();
    if (
      Math.min(box.width, box.height) < (el.matches(".plot") ? 90 : 60) ||
      box.bottom > innerHeight ||
      box.top < bar - 1
    )
      out.push(`chart: ${[box.left, box.top, box.right, box.bottom].map(Math.round).join(" ")}`);
    for (const w of words)
      if (!el.contains(w.el) && overlap(w.box, box)) out.push(`over the chart: ${say(w)}`);
  }
  for (const el of slide.querySelectorAll("dd")) {
    if (el.scrollWidth > el.clientWidth) out.push(`cut off: ${el.textContent}`);
  }
  return out;
}

const LONG_NAME = "FreeStyle Libre 3 Plus";

/** What else the dawn chapters can hold, with their words further down. */
const MORE_AT_DAWN = [
  { chapter: "Growth", growth: { figure: WrappedGrowthFigure.Gmi, from: 7.4, to: 6.8 } },
  { chapter: "Growth", growth: { figure: WrappedGrowthFigure.Cv, from: 38, to: 33 } },
  {
    chapter: "Crew",
    crew: {
      people: Array.from({ length: 8 }, (_, i) => ({ name: `Friend ${i + 1}` })),
      total: 8,
      alerts: 40,
      hero: { name: "Friend 1", times: 30, medianSeconds: 45 },
    },
  },
  {
    chapter: "Crew",
    lineup: {
      devices: [LONG_NAME, ...Array.from({ length: 7 }, (_, i) => `Companion device ${i + 1}`)].map(
        (name) => ({ name })
      ),
      since: "2024-02-04",
    },
  },
].map((slide) => ({
  kind: slide.growth ? K.Growth : slide.lineup ? K.Lineup : K.Crew,
  seconds: 600,
  ...slide,
})) as WrappedSlide[];

const DAWN = ["Growth", "Back", "Crew"];
const NIGHT = CHAPTERS.map(([chapter]) => chapter).filter((id) => ![...DAWN, "Coda"].includes(id));

/** Makes each sentence of the page longer by `share`, as some translations are. */
function lengthen(slide: Element, share: number) {
  for (const el of slide.querySelectorAll(".text-wrapped-lead, .text-wrapped-body")) {
    for (const node of el.childNodes) {
      const text = node.textContent!.trim();
      if (node.nodeType === Node.TEXT_NODE && text.length > 14)
        node.textContent = ` ${text} ${text.slice(0, Math.round(text.length * share))} `;
    }
  }
  dispatchEvent(new Event("resize"));
}

/** The words of `chapters` that the browser paints with less than the 4.5:1 of WCAG AA. */
async function hardToRead(chapters: string[], width: number, height: number, longer = 0) {
  await page.viewport(width, height);
  const slides = [...story.slides!, ...MORE_AT_DAWN]
    .filter((slide) => chapters.includes(slide.chapter!))
    // Eight devices under a name of three lines do not fit a screen this low.
    .filter((slide) => height > 650 || slide.lineup?.devices?.[0]?.name !== LONG_NAME)
    .sort((a, b) => chapters.indexOf(a.chapter!) - chapters.indexOf(b.chapter!));
  await render(PublicStory, {
    // The cover names the chapters of the whole story.
    story: { ...story, slides: chapters === NIGHT ? story.slides! : slides, dots: [] },
    referralLink: null,
    title: "",
  });
  await document.fonts.ready;
  const low: Record<string, number> = {};
  const pages = slides.length + chapters.filter((id) => id !== "Cover").length;
  const seen = new Set<Element>();
  for (let step = 0; step < pages; step++) {
    await expect.poll(() => document.querySelector(".horizon.shown")).not.toBeNull();
    const slide = [...document.querySelectorAll("[data-story-slide]")].at(-1)!;
    seen.add(slide);
    if (longer > 0) lengthen(slide, longer);
    const words = wordsOn(slide).filter((el) => !el.closest(".sr-only, .face"));
    for (const [text, ratio] of Object.entries(await lowestContrast(words)))
      if (ratio < 4.5) low[text] = Math.round(ratio * 10) / 10;
    await userEvent.keyboard("{ArrowRight}");
  }
  expect(seen.size).toBe(pages);
  return low;
}

describe("every word reads against the sky", () => {
  const still = document.createElement("style");
  // The slide that leaves fades for a while; without it each page can be measured at once.
  still.textContent = `* { animation: none !important; transition: none !important }
    [data-story-slide]:not(:last-child) { visibility: hidden !important }`;
  beforeEach(() => void document.head.append(still));
  afterEach(() => still.remove());

  const SHORT = [
    [667, 375],
    [568, 320],
    [932, 430],
    [375, 553],
    [360, 640],
    [375, 667],
    [412, 740],
  ] as const;
  const TALL = [
    [412, 760],
    [360, 800],
    [390, 844],
    [412, 915],
    [1280, 800],
    [1920, 1080],
  ] as const;

  it.each([...SHORT, ...TALL])("at dawn on %i by %i", { timeout: 60_000 }, async (w, h) => {
    expect(await hardToRead(DAWN, w, h)).toEqual({});
  });

  it.each([
    [390, 664],
    [360, 760],
    [390, 844],
  ])("at dawn with longer sentences on %i by %i", { timeout: 60_000 }, async (w, h) => {
    expect(await hardToRead(DAWN, w, h, 0.35)).toEqual({});
  });

  // One screen of each kind: sideways, short, tall, and a desktop.
  it.each([SHORT[1], SHORT[3], SHORT[5], TALL[0], TALL[2], TALL[4]])(
    "at night on %i by %i",
    { timeout: 60_000 },
    async (w, h) => {
      expect(await hardToRead(NIGHT, w, h)).toEqual({});
    }
  );
});

const SCREENS = [
  ["held sideways", 667, 375],
  ["held sideways, with the browser's bars", 667, 320],
  ["held sideways, small", 568, 320],
  ["held sideways, large", 932, 430],
  ["split, nearly as tall as wide", 667, 500],
  ["in a low window", 1280, 540],
  ["upright", 375, 667],
  ["upright, small", 360, 640],
  ["upright, small, with the browser's bars", 375, 553],
  ["upright, large", 412, 915],
] as const;

describe("the whole story on a phone", () => {
  const still = document.createElement("style");
  still.textContent = "* { animation: none !important; transition: none !important }";
  beforeEach(() => void document.head.append(still));
  afterEach(() => still.remove());

  it.each(SCREENS)("fits its owner's last page %s, %i by %i", async (_name, width, height) => {
    await page.viewport(width, height);
    await render(OwnerLastPage, { story });
    await expect.element(page.getByRole("button", { name: "Share your whole year" })).toBeVisible();
    expect(misfits(document.querySelector("[data-story-slide]")!)).toEqual([]);
  });

  const told = [WrappedUnit.Mmol, WrappedUnit.Mgdl].flatMap((unit) =>
    SCREENS.map(([name, width, height]) => [name, width, height, unit] as const)
  );
  it.each(told)(
    "fits %s, %i by %i, in %s",
    { timeout: 60_000 },
    async (_name, width, height, unit) => {
      await page.viewport(width, height);
      await render(PublicStory, {
        story: unit === WrappedUnit.Mgdl ? inMgdl : story,
        referralLink: "https://example.com/",
        title: "Shared year",
      });
      await document.fonts.ready;
      const slides = () => [...document.querySelectorAll<HTMLElement>("[data-story-slide]")];
      const found: Record<string, string[]> = {};
      const seen = new Set<Element>();
      for (;;) {
        const slide = slides().at(-1)!;
        if (seen.has(slide)) break;
        seen.add(slide);
        const out = misfits(slide);
        if (out.length > 0)
          found[`${seen.size} ${slide.textContent!.trim().replace(/\s+/g, " ").slice(0, 40)}`] =
            out;
        await userEvent.keyboard("{ArrowRight}");
      }
      expect(seen.size).toBe(story.slides!.length + 9 + 1);
      expect(JSON.stringify(found, null, 1)).toBe("{}");
    }
  );
});
