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
export function plotOf(entry: SlideEntry<WrappedSlide>, story: WrappedStory, registry: Registry): CardPlot | null {
  const reg = registry.for(entry);
  const box = reg?.el.getBoundingClientRect();
  if (!reg || !box || box.width <= 0 || box.height <= 0) return null;
  return { build: cardBuild(entry.slide, story) ?? reg.build, box: { w: box.width, h: box.height } };
}

export function layoutFor(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  measure: (text: string, font: string) => number,
  size: CardSize,
  registry: Registry = sharedRegistry,
): CardLayout | null {
  const year = story.year ?? 0;
  const base = {
    size,
    title: yourYear(year),
    chapter: entry.chapter,
    plot: plotOf(entry, story, registry),
    dots: storyDots(story),
    days: story.days?.length ?? 0,
    range: { low: story.rangeLowMgdl ?? 70, high: story.rangeHighMgdl ?? 180 },
    measure,
  };
  const wide = size.id === PREVIEW.id;
  if (entry.slide.kind === WrappedSlideKind.Coda) {
    const input = { ...base, summary: summaryText(entry.slide.coda ?? {}, story) };
    return wide ? layoutPreviewCard(input) : layoutSummaryCard(input);
  }
  const text = cardText(entry.slide, story);
  if (!text) return null;
  return wide ? layoutPreviewCard({ ...base, text }) : layoutSlideCard({ ...base, text });
}

/** A drawn card: the PNG, and its words as the image's text alternative. */
export interface ShareCard {
  file: File;
  text: string;
}

/**
 * The card for a story entry at `size`. `host` must sit in the story, where the chapter accent is
 * set, so the card's paints match the story's.
 */
export async function renderShareCard(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  host: Element,
  size: CardSize,
  registry: Registry = sharedRegistry,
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
  const layout = layoutFor(entry, story, measure, size, registry);
  if (!layout) throw new Error("This slide has no card.");
  drawCard(g, layout, readPaints(host));

  const blob = await new Promise<Blob | null>((done) => canvas.toBlob(done, "image/png"));
  if (!blob) throw new Error("This browser cannot make the image.");
  const file = new File([blob], cardFileName(story.year ?? 0, entry.slide.kind ?? "slide", size.id), { type: "image/png" });
  return { file, text: layout.text };
}

/** Whether sharing failed because the person closed the share sheet. */
export function isShareCancel(err: unknown): boolean {
  return err instanceof DOMException && err.name === "AbortError";
}
