// The browser side of a share card: the slide's registered formation and its box, the theme's
// paints, the fonts, and a canvas to draw the laid-out card on.
import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import {
  registry as sharedRegistry,
  type Build,
  type FieldDot,
  type Registry,
} from "../engine/dot-field.svelte.js";
import { readPaints } from "../engine/paints.js";
import { sectionOf } from "../engine/slide-sections.js";
import type { SlideEntry } from "../engine/story.js";
import { calendar } from "../formations/formations.js";
import { growthWaffle } from "../formations/growth-formations.js";
import {
  PREVIEW,
  drawCard,
  layoutPreviewCard,
  layoutSlideCard,
  layoutSummaryCard,
  type CardLabel,
  type CardLayout,
  type CardPlot,
  type CardSize,
  type Tone,
} from "./card-layout.js";
import { cardFileName, cardText, summaryText, yourYear } from "./card-text.svelte.js";

/** The faces and weights a card sets its text in. */
const FONTS = [
  "220 76px Montserrat",
  "600 76px Montserrat",
  "400 38px Montserrat",
  "500 42px Cabin",
  "600 56px Cabin",
  "700 200px Cabin",
];

function storyDots(story: WrappedStory): FieldDot[] {
  return (story.dots ?? []).map((d) => ({
    day: d.day ?? 0,
    minute: d.minute ?? 0,
    mgdl: d.mgdl ?? 0,
  }));
}

/**
 * The chart a slide's card takes in place of the one it has registered: a slide whose chart moves
 * on as it plays shows its end state. The full-days slide hands its dots to the skyline once that
 * has drawn, so its card takes the calendar; the growth slide's waffle moves to the later period.
 */
function cardBuild(slide: WrappedSlide, story: WrappedStory): Build | null {
  if (slide.kind === WrappedSlideKind.FullDays) return calendar(story.days ?? []);
  if (slide.kind === WrappedSlideKind.Growth && slide.growth)
    return growthWaffle(slide.growth, true);
  return null;
}

/**
 * Marks what a slide gives its card beyond the words `cardText` writes: `data-card-note` on the
 * words under its chart, and `data-card-labels` on a chart label or a group of them, valued
 * `accent` where the slide sets them in the chapter accent. A slide marks nothing that names
 * another person.
 */
export const CARD_NOTE = "data-card-note";
export const CARD_LABELS = "data-card-labels";

/** The slide on screen that shows `entry`: the one holding its chart, or else its section. */
function slideRoot(entry: SlideEntry<WrappedSlide>, registry: Registry): Element | null {
  return registry.for(entry)?.el.closest("[data-story-slide]") ?? sectionOf(entry);
}

const flatText = (el: Element) => (el.textContent ?? "").replace(/\s+/g, " ").trim();

/** The labels the slide marks, placed in the pixels of the chart's box. */
function labelsOf(root: Element, box: DOMRect): CardLabel[] {
  const labels: CardLabel[] = [];
  // A mark inside another (the best month among the months) sets only its own tone.
  const groups = [...root.querySelectorAll(`[${CARD_LABELS}]`)].filter(
    (el) => !el.parentElement?.closest(`[${CARD_LABELS}]`)
  );
  for (const group of groups) {
    const texts = [group, ...group.querySelectorAll("*")].filter((el) =>
      [...el.childNodes].some(
        (node) => node.nodeType === Node.TEXT_NODE && !!node.textContent?.trim()
      )
    );
    // A label is the outermost element that holds text of its own, with any words set inside it.
    const leaves = texts.filter((el) => !texts.some((outer) => outer !== el && outer.contains(el)));
    for (const leaf of leaves) {
      const text = flatText(leaf);
      // The words, not their box: a label centred in a wide cell starts where its text does.
      const range = document.createRange();
      range.selectNodeContents(leaf);
      const lines = [...range.getClientRects()].filter((line) => line.width > 0);
      const first = lines[0];
      if (!text || !first) continue;
      const style = getComputedStyle(leaf);
      const size = parseFloat(style.fontSize) || 12;
      const tone: Tone =
        leaf.closest(`[${CARD_LABELS}]`)?.getAttribute(CARD_LABELS) === "accent"
          ? "accent"
          : "muted";
      labels.push({
        text,
        x: Math.min(...lines.map((line) => line.left)) - box.left,
        y: first.top - box.top + (first.height - size) / 2 + size * 0.8,
        size,
        weight: parseInt(style.fontWeight, 10) || 500,
        tone,
      });
    }
  }
  return labels;
}

/**
 * Ends the slide's entrances, which a card would otherwise catch part way through their rise: the
 * story holds still under the share view, so the slide only reaches the state it was heading for.
 */
function settle(root: Element) {
  for (const animation of root.getAnimations({ subtree: true })) {
    if (Number.isFinite(animation.effect?.getComputedTiming().endTime ?? Infinity))
      animation.finish();
  }
}

/** The words the slide marks as its note, in reading order. */
export function noteOf(
  entry: SlideEntry<WrappedSlide>,
  registry: Registry = sharedRegistry
): string | null {
  const root = slideRoot(entry, registry);
  if (!root) return null;
  const note = [...root.querySelectorAll(`[${CARD_NOTE}]`)].map(flatText).filter(Boolean).join(" ");
  return note || null;
}

/**
 * The slide's chart: the formation it registered, or its card's, the box it fills on screen and its
 * labels.
 */
export function plotOf(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  registry: Registry,
  slide: WrappedSlide = entry.slide
): CardPlot | null {
  const root = slideRoot(entry, registry);
  if (root) settle(root);
  const reg = registry.for(entry);
  const box = reg?.el.getBoundingClientRect();
  if (!reg || !box || box.width <= 0 || box.height <= 0) return null;
  return {
    build: cardBuild(slide, story) ?? reg.build,
    box: { w: box.width, h: box.height },
    labels: root ? labelsOf(root, box) : [],
  };
}

/**
 * What a public link's images are drawn from: the slide and the story the server would publish
 * (`getSnapshot`), never the story on screen, which can hold names and data the person may not
 * give.
 */
export interface PublishedCard {
  slide: WrappedSlide;
  story: WrappedStory;
}

/**
 * Whether the published slide is the one on screen, so the chart its formation drew may stand on
 * the card: a formation is built from its own slide, so a slide the server changed (the crew's
 * names gone, say) draws no chart rather than the one on screen.
 */
function sameSlide(shown: WrappedSlide, published: WrappedSlide): boolean {
  return JSON.stringify(shown) === JSON.stringify(published);
}

/**
 * The card of `entry` at `size`. With `published`, its words, dots and days come from that alone,
 * and the chart, its labels and the note on screen stand only when the published slide is the one
 * shown.
 */
export function layoutFor(
  entry: SlideEntry<WrappedSlide>,
  shownStory: WrappedStory,
  measure: (text: string, font: string) => number,
  size: CardSize,
  registry: Registry = sharedRegistry,
  published?: PublishedCard
): CardLayout | null {
  const slide = published?.slide ?? entry.slide;
  const story = published?.story ?? shownStory;
  const year = story.year ?? 0;
  // What the slide on screen shows stands on the card only when it is the slide being drawn.
  const shown = !published || sameSlide(entry.slide, slide);
  const base = {
    size,
    title: yourYear(year),
    chapter: entry.chapter,
    plot: shown ? plotOf(entry, story, registry, slide) : null,
    note: shown ? noteOf(entry, registry) : null,
    dots: storyDots(story),
    days: story.days?.length ?? 0,
    range: { low: story.rangeLowMgdl ?? 70, high: story.rangeHighMgdl ?? 180 },
    measure,
  };
  const wide = size.id === PREVIEW.id;
  if (slide.kind === WrappedSlideKind.Coda) {
    const input = { ...base, summary: summaryText(slide.coda ?? {}, story) };
    return wide ? layoutPreviewCard(input) : layoutSummaryCard(input);
  }
  const text = cardText(slide, story);
  if (!text) return null;
  return wide ? layoutPreviewCard({ ...base, text }) : layoutSlideCard({ ...base, text });
}

/** A drawn card: the PNG, and its words as the image's text alternative. */
export interface ShareCard {
  file: File;
  text: string;
}

/**
 * The card for a story entry at `size`, drawn from `published` when it is given (see layoutFor).
 * `host` must sit in the story, where the chapter accent is set, so the card's paints match the
 * story's.
 */
export async function renderShareCard(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  host: Element,
  size: CardSize,
  registry: Registry = sharedRegistry,
  published?: PublishedCard
): Promise<ShareCard> {
  await Promise.all(FONTS.map((font) => document.fonts.load(font)));
  await document.fonts.ready;

  const canvas = document.createElement("canvas");
  canvas.width = size.w;
  canvas.height = size.h;
  const g = canvas.getContext("2d");
  if (!g) throw new Error("This browser cannot draw the image.");

  const measure = (text: string, font: string) => {
    g.font = font;
    return g.measureText(text).width;
  };
  const layout = layoutFor(entry, story, measure, size, registry, published);
  if (!layout) throw new Error("This slide has no card.");
  drawCard(g, layout, readPaints(host));

  const blob = await new Promise<Blob | null>((done) => canvas.toBlob(done, "image/png"));
  if (!blob) throw new Error("This browser cannot make the image.");
  const named = published ?? { slide: entry.slide, story };
  const file = new File(
    [blob],
    cardFileName(named.story.year ?? 0, named.slide.kind ?? "slide", size.id),
    {
      type: "image/png",
    }
  );
  return { file, text: layout.text };
}

/** Whether sharing failed because the person closed the share sheet. */
export function isShareCancel(err: unknown): boolean {
  return err instanceof DOMException && err.name === "AbortError";
}
