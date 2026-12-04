// The browser side of a share card: the slide's registered formation and its box, the theme's
// paints, the fonts, and a canvas to draw the laid-out card on.
import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import { registry as sharedRegistry, type Build, type FieldDot, type Registry } from "../engine/dot-field.svelte.js";
import { readPaints } from "../engine/paints.js";
import type { SlideEntry } from "../engine/story.js";
import { calendar } from "../formations/formations.js";
import { growthWaffle } from "../formations/growth-formations.js";
import {
  PREVIEW,
  drawCard,
  layoutPreviewCard,
  layoutSlideCard,
  layoutSummaryCard,
  type CardLayout,
  type CardPlot,
  type CardSize,
} from "./card-layout.js";
import { cardFileName, cardText, summaryText, yourYear } from "./card-text.svelte.js";

/** The faces and weights a card sets its text in. */
const FONTS = ["220 76px Montserrat", "600 76px Montserrat", "400 38px Montserrat", "500 42px Cabin", "600 56px Cabin", "700 200px Cabin"];

function storyDots(story: WrappedStory): FieldDot[] {
  return (story.dots ?? []).map((d) => ({ day: d.day ?? 0, minute: d.minute ?? 0, mgdl: d.mgdl ?? 0 }));
}

/**
 * The chart a slide's card takes in place of the one it has registered: a slide whose chart moves
 * on as it plays shows its end state. The full-days slide hands its dots to the skyline once that
 * has drawn, so its card takes the calendar; the growth slide's waffle moves to the later period.
 */
function cardBuild(slide: WrappedSlide, story: WrappedStory): Build | null {
  if (slide.kind === WrappedSlideKind.FullDays) return calendar(story.days ?? []);
  if (slide.kind === WrappedSlideKind.Growth && slide.growth) return growthWaffle(slide.growth, true);
  return null;
}

/** The slide's chart: the formation it registered, or its card's, and the box it fills on screen. */
export function plotOf(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  registry: Registry,
  slide: WrappedSlide = entry.slide,
): CardPlot | null {
  const reg = registry.for(entry);
  const box = reg?.el.getBoundingClientRect();
  if (!reg || !box || box.width <= 0 || box.height <= 0) return null;
  return { build: cardBuild(slide, story) ?? reg.build, box: { w: box.width, h: box.height } };
}

/**
 * What a public link's images are drawn from: the slide and the story the server would publish
 * (`getSnapshot`), never the story on screen, which can hold names and data the person may not give.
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
 * and the chart on screen stands only when the published slide is the one shown.
 */
export function layoutFor(
  entry: SlideEntry<WrappedSlide>,
  shownStory: WrappedStory,
  measure: (text: string, font: string) => number,
  size: CardSize,
  registry: Registry = sharedRegistry,
  published?: PublishedCard,
): CardLayout | null {
  const slide = published?.slide ?? entry.slide;
  const story = published?.story ?? shownStory;
  const year = story.year ?? 0;
  const base = {
    size,
    title: yourYear(year),
    chapter: entry.chapter,
    plot: published && !sameSlide(entry.slide, slide) ? null : plotOf(entry, story, registry, slide),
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
  published?: PublishedCard,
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
  const file = new File([blob], cardFileName(named.story.year ?? 0, named.slide.kind ?? "slide", size.id), {
    type: "image/png",
  });
  return { file, text: layout.text };
}

/** Whether sharing failed because the person closed the share sheet. */
export function isShareCancel(err: unknown): boolean {
  return err instanceof DOMException && err.name === "AbortError";
}
