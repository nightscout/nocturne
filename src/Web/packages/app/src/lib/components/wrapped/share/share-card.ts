// The browser side of a share card: the slide's registered formation and its box, the theme's
// paints, the fonts, and a canvas to draw the laid-out card on.
import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import {
  PAINT_SOURCES,
  registry as sharedRegistry,
  type FieldDot,
  type Paint,
  type Registry,
} from "../engine/dot-field.svelte.js";
import type { Rgb } from "../engine/field.js";
import type { SlideEntry } from "../engine/story.js";
import { calendar } from "../formations/formations.js";
import { CARD, drawCard, layoutSlideCard, layoutSummaryCard, type CardLayout, type CardPlot } from "./card-layout.js";
import { cardFileName, cardText, summaryText, yourYear } from "./card-text.svelte.js";

/** The faces and weights a card sets its text in. */
const FONTS = ["220 76px Montserrat", "600 76px Montserrat", "400 38px Montserrat", "500 42px Cabin", "600 56px Cabin", "700 200px Cabin"];

/**
 * The theme's colour for each paint, read from `host`'s computed style the way the dot field
 * reads it, so a card's dots match the story's. `host` must sit in the story, where the chapter
 * accent is set.
 */
export function resolvePaints(host: Element): Record<Paint, Rgb> {
  const probe = document.createElement("canvas").getContext("2d", { willReadFrequently: true });
  const style = getComputedStyle(host);
  const read = (css: string): Rgb => {
    if (!probe) return [255, 255, 255];
    probe.clearRect(0, 0, 1, 1);
    probe.fillStyle = "#fff";
    probe.fillStyle = css.trim() || "#fff";
    probe.fillRect(0, 0, 1, 1);
    const [r, g, b] = probe.getImageData(0, 0, 1, 1).data;
    return [r ?? 255, g ?? 255, b ?? 255];
  };
  const entries = (Object.entries(PAINT_SOURCES) as [Paint, string | Rgb][]).map(([paint, source]) => [
    paint,
    typeof source === "string" ? read(style.getPropertyValue(source)) : source,
  ]);
  return Object.fromEntries(entries) as Record<Paint, Rgb>;
}

function storyDots(story: WrappedStory): FieldDot[] {
  return (story.dots ?? []).map((d) => ({ day: d.day ?? 0, minute: d.minute ?? 0, mgdl: d.mgdl ?? 0 }));
}

/**
 * The slide's chart: the formation it registered and the box it fills on screen. The full-days
 * slide hands its dots to the skyline once that has drawn, so its card takes the calendar.
 */
function plotOf(entry: SlideEntry<WrappedSlide>, story: WrappedStory, registry: Registry): CardPlot | null {
  const reg = registry.for(entry);
  const box = reg?.el.getBoundingClientRect();
  if (!reg || !box || box.width <= 0 || box.height <= 0) return null;
  const build = entry.slide.kind === WrappedSlideKind.FullDays ? calendar(story.days ?? []) : reg.build;
  return { build, box: { w: box.width, h: box.height } };
}

export function layoutFor(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  measure: (text: string, font: string) => number,
  registry: Registry = sharedRegistry,
): CardLayout | null {
  const year = story.year ?? 0;
  const base = {
    title: yourYear(year),
    chapter: entry.chapter,
    plot: plotOf(entry, story, registry),
    dots: storyDots(story),
    days: story.days?.length ?? 0,
    range: { low: story.rangeLowMgdl ?? 70, high: story.rangeHighMgdl ?? 180 },
    measure,
  };
  if (entry.slide.kind === WrappedSlideKind.Coda) {
    return layoutSummaryCard({ ...base, summary: summaryText(entry.slide.coda ?? {}, story) });
  }
  const text = cardText(entry.slide, story);
  return text ? layoutSlideCard({ ...base, text }) : null;
}

/** The card for a story entry as a PNG file. `host` is an element in the story, for its paints. */
export async function renderShareCard(
  entry: SlideEntry<WrappedSlide>,
  story: WrappedStory,
  host: Element,
  registry: Registry = sharedRegistry,
): Promise<File> {
  await Promise.all(FONTS.map((font) => document.fonts.load(font)));
  await document.fonts.ready;

  const canvas = document.createElement("canvas");
  canvas.width = CARD.w;
  canvas.height = CARD.h;
  const g = canvas.getContext("2d");
  if (!g) throw new Error("This browser cannot draw the image.");

  const measure = (text: string, font: string) => {
    g.font = font;
    return g.measureText(text).width;
  };
  const layout = layoutFor(entry, story, measure, registry);
  if (!layout) throw new Error("This slide has no card.");
  drawCard(g, layout, resolvePaints(host));

  const blob = await new Promise<Blob | null>((done) => canvas.toBlob(done, "image/png"));
  if (!blob) throw new Error("This browser cannot make the image.");
  return new File([blob], cardFileName(story.year ?? 0, entry.slide.kind ?? "slide"), { type: "image/png" });
}
