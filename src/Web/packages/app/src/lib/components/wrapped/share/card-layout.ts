// A share card as positions and text lines, at one of three sizes, and the drawing of it on any 2D
// context. Nothing here reads the DOM: the caller measures text and resolves the paints.
import { CHAPTERS } from "../engine/chapters.js";
import type { ChapterId } from "../engine/chapter-ids.js";
import type { Build, BuildContext, FieldDot } from "../engine/dot-field.svelte.js";
import type { Paint } from "../engine/paints.js";
import { makeStars, mixRgb, type Rgb } from "../engine/field.js";
import type { CardFigure, CardSummary, CardText } from "./card-text.svelte.js";

/** A card's size and every measure that follows from its height. */
export interface CardSize {
  /** Names the size in the image's file name. */
  id: "story" | "feed" | "preview";
  w: number;
  h: number;
  pad: number;
  /** Where the card's content may start and must end, under the top line and over the mark. */
  top: number;
  bottom: number;
  gap: number;
  /** The baselines of the top line and of the wordmark. */
  titleY: number;
  markY: number;
  /** The scale of the body's type and of the gaps inside its blocks. */
  type: number;
}

/** 9:16, for a story on Instagram or TikTok. */
export const STORY: CardSize = {
  id: "story",
  w: 1080,
  h: 1920,
  pad: 96,
  top: 230,
  bottom: 1730,
  gap: 56,
  titleY: 140,
  markY: 1838,
  type: 1,
};
/** 4:5, for a post in a feed, and the image a public link shows. */
export const FEED: CardSize = {
  id: "feed",
  w: 1080,
  h: 1350,
  pad: 88,
  top: 196,
  bottom: 1176,
  gap: 44,
  titleY: 124,
  markY: 1286,
  type: 1,
};
/** About 1.91:1, the link preview other sites show. Its words and chart sit side by side. */
export const PREVIEW: CardSize = {
  id: "preview",
  w: 1200,
  h: 630,
  pad: 56,
  top: 120,
  bottom: 560,
  gap: 32,
  titleY: 78,
  markY: 600,
  type: 0.6,
};

export const CARD_SIZES: readonly CardSize[] = [STORY, FEED, PREVIEW];

/** The share of the preview's width its words take; the chart takes the rest. */
const PREVIEW_WORDS = 0.52;

/** The field's own seed (DotField), so a card's stars sit where the story's did. */
const STAR_SEED = 2026;
/** A formation is sized for a phone's slide; past this it would only blur. */
const MAX_PLOT_SCALE = 3.4;
/** Below this height a plot reads as noise, so the card leaves it out. */
const MIN_PLOT_HEIGHT = 240;
const STAR_SIZE = 2.4;
const WORDMARK = "Nocturne";

/** The card's type: ink, and muted ink at this alpha. */
export const INK: Rgb = [248, 250, 252];
export const MUTED_ALPHA = 0.74;

export type Family = "brand" | "body";
export type Tone = "ink" | "muted" | "accent";

export interface RunStyle {
  size: number;
  weight: number;
  family: Family;
  tone: Tone;
}

export interface TextRun extends RunStyle {
  text: string;
  width: number;
}

/** One line of text: `x` is its left edge and `y` its baseline. */
export interface CardLine {
  runs: TextRun[];
  x: number;
  y: number;
  width: number;
}

export interface CardDot {
  x: number;
  y: number;
  r: number;
  c: Paint;
  a: number;
}

export interface Rect {
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface CardLayout {
  size: CardSize;
  chapter: ChapterId;
  lines: CardLine[];
  /** The card's words in reading order, without its frame: the image's text alternative. */
  text: string;
  /** The box the slide's chart was scaled into, or null when the card has none. */
  plot: Rect | null;
  dots: CardDot[];
}

/** The width of `text` set in `font` (a CSS font shorthand). */
export type Measure = (text: string, font: string) => number;

/**
 * A label the slide sets on or beside its chart, such as an axis's hours, in the pixels of the
 * chart's box on screen: `x` is its left edge and `y` its baseline, from the box's top left
 * corner.
 */
export interface CardLabel {
  text: string;
  x: number;
  y: number;
  size: number;
  weight: number;
  tone: Tone;
}

/** The slide's formation, the size of the box it was drawn in on screen, and the labels on it. */
export interface CardPlot {
  build: Build;
  box: { w: number; h: number };
  labels?: readonly CardLabel[];
}

export interface CardBase {
  size: CardSize;
  /** The card's top line: "Your 2026". */
  title: string;
  chapter: ChapterId;
  plot: CardPlot | null;
  dots: readonly FieldDot[];
  days: number;
  range: { low: number; high: number };
  measure: Measure;
  /** The words the slide sets under its chart, as the slide reads. */
  note?: string | null;
}

export interface SlideCardInput extends CardBase {
  text: CardText;
}

export interface SummaryCardInput extends CardBase {
  summary: CardSummary;
}

// @wc-ignore
// CSS font stacks, not copy.
const FAMILIES: Record<Family, string> = {
  brand: "Montserrat, sans-serif",
  body: "Cabin, sans-serif",
};

export const fontOf = (style: RunStyle) =>
  `${style.weight} ${style.size}px ${FAMILIES[style.family]}`;

/** The lead split where the slide sets its words in the accent. */
export function markParts(
  lead: string,
  marks: readonly string[]
): { text: string; accent: boolean }[] {
  const parts: { text: string; accent: boolean }[] = [];
  let from = 0;
  for (const mark of marks) {
    if (!mark) continue;
    const at = lead.indexOf(mark, from);
    if (at < 0) continue;
    if (at > from) parts.push({ text: lead.slice(from, at), accent: false });
    parts.push({ text: mark, accent: true });
    from = at + mark.length;
  }
  if (from < lead.length) parts.push({ text: lead.slice(from), accent: false });
  return parts;
}

interface Block {
  lines: CardLine[];
  height: number;
}

const emptyBlock = (): Block => ({ lines: [], height: 0 });

/** The smallest a paragraph shrinks to fit its widest word. */
const MIN_TEXT_SCALE = 0.25;

function run(text: string, style: RunStyle, measure: Measure): TextRun {
  return { ...style, text, width: measure(text, fontOf(style)) };
}

/** A line's runs with the space at its end dropped, and its width. */
function closeLine(runs: TextRun[], measure: Measure): { runs: TextRun[]; width: number } {
  const last = runs[runs.length - 1];
  if (last && last.text.endsWith(" "))
    runs[runs.length - 1] = run(last.text.trimEnd(), last, measure);
  const kept = runs.filter((r) => r.text.length > 0);
  return { runs: kept, width: kept.reduce((sum, r) => sum + r.width, 0) };
}

/**
 * Words set one after another and broken into lines no wider than `maxWidth`, at the first of
 * `scales` (of the styles' sizes) that fits in `maxLines` with no word wider than the line. Past
 * the last scale it keeps the lines it has, made smaller until the widest word fits.
 */
function paragraph(
  parts: readonly { text: string; style: RunStyle }[],
  maxWidth: number,
  measure: Measure,
  opts: {
    lineHeight: number;
    maxLines: number;
    scales: readonly number[];
    align: "left" | "center";
  }
): Block {
  const scales = opts.scales.length ? opts.scales : [1];
  for (let k = 0; k < scales.length; k++) {
    const scale = scales[k]!;
    // A word that goes on from the one before it with no space, where the style changes inside a
    // word (an accent mark and the full stop after it), may not start a line.
    const words: { run: TextRun; glued: boolean }[] = [];
    for (const { text, style } of parts) {
      const sized = { ...style, size: Math.round(style.size * scale) };
      (text.match(/\S+\s*|\s+/g) ?? []).forEach((w, i) => {
        const prev = words[words.length - 1];
        const glued = i === 0 && !!prev && !/\s$/.test(prev.run.text) && !/^\s/.test(w);
        words.push({ run: run(w, sized, measure), glued });
      });
    }
    const lines: TextRun[][] = [[]];
    let width = 0;
    let widest = 0;
    /**
     * Where the words that may not be parted, the last one with those glued to it, start on the
     * line.
     */
    let wordStart = 0;
    for (const { run: word, glued } of words) {
      let line = lines[lines.length - 1]!;
      const joined = glued && line.length > 0;
      const before = joined ? line.slice(wordStart).reduce((sum, r) => sum + r.width, 0) : 0;
      const bare = measure(word.text.trimEnd(), fontOf(word));
      widest = Math.max(widest, before + bare);
      if (line.length > 0 && width + bare > maxWidth) {
        if (!joined) {
          lines.push([]);
          width = 0;
          if (/^\s+$/.test(word.text)) continue;
        } else if (wordStart > 0) {
          const moved = line.splice(wordStart);
          lines.push(moved);
          width = before;
        }
        line = lines[lines.length - 1]!;
        if (joined) wordStart = 0;
      }
      if (!joined) wordStart = line.length;
      line.push(word);
      width += word.width;
    }
    const fits = widest <= maxWidth;
    const last = k === scales.length - 1;
    if (!last && (!fits || lines.length > opts.maxLines)) continue;
    if (!fits && scale > MIN_TEXT_SCALE) {
      const smaller = Math.max(MIN_TEXT_SCALE, scale * (maxWidth / widest) * 0.98);
      return paragraph(parts, maxWidth, measure, { ...opts, scales: [smaller] });
    }

    const block = emptyBlock();
    for (const raw of lines) {
      const { runs, width: w } = closeLine(merge(raw, measure), measure);
      if (runs.length === 0) continue;
      const size = Math.max(...runs.map((r) => r.size));
      block.lines.push({
        runs,
        x: opts.align === "center" ? (maxWidth - w) / 2 : 0,
        y: block.height + size * 0.8,
        width: w,
      });
      block.height += size * opts.lineHeight;
    }
    return block;
  }
  return emptyBlock();
}

/** Neighbouring words of one style as one run, so a line draws in as few calls as it can. */
function merge(words: readonly TextRun[], measure: Measure): TextRun[] {
  const out: TextRun[] = [];
  for (const word of words) {
    const prev = out[out.length - 1];
    if (
      prev &&
      prev.size === word.size &&
      prev.weight === word.weight &&
      prev.family === word.family &&
      prev.tone === word.tone
    ) {
      out[out.length - 1] = run(prev.text + word.text, prev, measure);
    } else {
      out.push(word);
    }
  }
  return out;
}

/** One line set at `style`, made smaller until it fits `maxWidth`. */
function fitted(text: string, style: RunStyle, maxWidth: number, measure: Measure): TextRun {
  const first = run(text, style, measure);
  if (first.width <= maxWidth || first.width === 0) return first;
  return run(text, { ...style, size: Math.floor((style.size * maxWidth) / first.width) }, measure);
}

function offset(block: Block, dx: number, dy: number): CardLine[] {
  return block.lines.map((line) => ({ ...line, x: line.x + dx, y: line.y + dy }));
}

function stack(blocks: readonly Block[], gap: number): Block {
  const out = emptyBlock();
  for (const block of blocks) {
    if (block.lines.length === 0) continue;
    if (out.lines.length > 0) out.height += gap;
    out.lines.push(...offset(block, 0, out.height));
    out.height += block.height;
  }
  return out;
}

const LEAD: RunStyle = { size: 76, weight: 220, family: "brand", tone: "ink" };
const LEAD_MARK: RunStyle = { size: 76, weight: 600, family: "brand", tone: "accent" };
const FIGURE: RunStyle = { size: 200, weight: 700, family: "body", tone: "ink" };
const FIGURE_UNIT: RunStyle = { size: 56, weight: 600, family: "body", tone: "ink" };
const LABEL: RunStyle = { size: 42, weight: 500, family: "body", tone: "muted" };
const OVER: RunStyle = { size: 52, weight: 220, family: "brand", tone: "muted" };
const NOTE: RunStyle = { size: 40, weight: 400, family: "body", tone: "muted" };

/** `style` at a card's type scale. */
const typed = (style: RunStyle, type: number): RunStyle => ({
  ...style,
  size: Math.round(style.size * type),
});

const LEAD_SCALES = [1, 0.88, 0.76, 0.66];
/** Smaller lead sizes, tried one by one when a card's words alone overrun it. */
const LEAD_OVERRUN_SCALES = [0.6, 0.54, 0.48, 0.42];

function leadBlock(
  text: CardText,
  width: number,
  measure: Measure,
  type: number,
  scales: readonly number[]
): Block {
  const parts = markParts(text.lead, text.marks).map((p) => ({
    text: p.text,
    style: typed(p.accent ? LEAD_MARK : LEAD, type),
  }));
  return paragraph(parts, width, measure, { lineHeight: 1.14, maxLines: 5, scales, align: "left" });
}

/** One figure: the line over it, the value with its unit beside it, and the line under it. */
function figureColumn(
  figure: CardFigure,
  width: number,
  start: number,
  measure: Measure,
  type: number
): Block {
  const over = figure.over
    ? paragraph([{ text: figure.over, style: typed(OVER, type) }], width, measure, {
        lineHeight: 1.3,
        maxLines: 2,
        scales: [1],
        align: "left",
      })
    : emptyBlock();

  const unit = figure.unit ? run(` ${figure.unit}`, typed(FIGURE_UNIT, type), measure) : null;
  const value = fitted(
    figure.value,
    typed({ ...FIGURE, size: start }, type),
    width - (unit?.width ?? 0),
    measure
  );
  const runs = unit ? [value, unit] : [value];
  const valueBlock: Block = {
    lines: [{ runs, x: 0, y: value.size * 0.8, width: runs.reduce((sum, r) => sum + r.width, 0) }],
    height: value.size * 0.98,
  };

  const label = figure.label
    ? paragraph([{ text: figure.label, style: typed(LABEL, type) }], width, measure, {
        lineHeight: 1.3,
        maxLines: 3,
        scales: [1, 0.85],
        align: "left",
      })
    : emptyBlock();
  return stack([over, valueBlock, label], 14 * type);
}

/** The figures side by side, at most two. */
function figureBlock(
  figures: readonly CardFigure[],
  width: number,
  measure: Measure,
  type: number
): Block {
  const shown = figures.slice(0, 2);
  if (shown.length === 0) return emptyBlock();
  const gap = 48 * type;
  const colW = (width - gap * (shown.length - 1)) / shown.length;
  const start = shown.length > 1 ? 150 : FIGURE.size;
  const columns = shown.map((f) => figureColumn(f, colW, start, measure, type));
  return {
    lines: columns.flatMap((col, i) => offset(col, i * (colW + gap), 0)),
    height: Math.max(...columns.map((c) => c.height)),
  };
}

/** The top line (title, chapter hour) and the wordmark. */
function frame(title: string, chapter: ChapterId, measure: Measure, size: CardSize): CardLine[] {
  const style: RunStyle = { size: 40, weight: 600, family: "body", tone: "muted" };
  const left = run(title, style, measure);
  const clock = run(CHAPTERS[chapter].clock, style, measure);
  const mark = run(WORDMARK, { size: 38, weight: 400, family: "brand", tone: "ink" }, measure);
  return [
    { runs: [left], x: size.pad, y: size.titleY, width: left.width },
    { runs: [clock], x: size.w - size.pad - clock.width, y: size.titleY, width: clock.width },
    { runs: [mark], x: (size.w - mark.width) / 2 + 14, y: size.markY, width: mark.width },
  ];
}

/** The words of `lines`, a line at a time. */
const spoken = (lines: readonly CardLine[]) =>
  lines
    .map((line) =>
      line.runs
        .map((r) => r.text)
        .join("")
        .trim()
    )
    .filter(Boolean)
    .join(" ");

/** The small accent dot beside the wordmark. */
function wordmarkDot(lines: readonly CardLine[]): CardDot {
  const mark = lines[lines.length - 1]!;
  return { x: mark.x - 26, y: mark.y - 13, r: 9, c: "accent", a: 1 };
}

/** Below this size on the card a chart's labels cannot be read, so the card leaves them out. */
const MIN_LABEL_SIZE = 18;

/**
 * The chart's box with its labels, fitted: the scale, the size of both, and where the box sits in
 * it.
 */
interface PlotFit {
  s: number;
  w: number;
  h: number;
  dx: number;
  dy: number;
  labels: readonly CardLabel[];
}

/** The slide's chart box and the labels around it, scaled to fit `room`. */
function fitPlot(
  plot: CardPlot | null,
  room: { w: number; h: number },
  measure: Measure
): PlotFit | null {
  if (!plot || plot.box.w <= 0 || plot.box.h <= 0 || room.h < MIN_PLOT_HEIGHT) return null;
  const fitted = (labels: readonly CardLabel[]): PlotFit => {
    let left = 0;
    let top = 0;
    let right = plot.box.w;
    let bottom = plot.box.h;
    for (const label of labels) {
      left = Math.min(left, label.x);
      right = Math.max(right, label.x + measure(label.text, fontOf({ ...label, family: "body" })));
      top = Math.min(top, label.y - label.size * 0.8);
      bottom = Math.max(bottom, label.y + label.size * 0.25);
    }
    const w = right - left;
    const h = bottom - top;
    const s = Math.min(room.w / w, room.h / h, MAX_PLOT_SCALE);
    return { s, w: w * s, h: h * s, dx: -left * s, dy: -top * s, labels };
  };
  const labels = plot.labels ?? [];
  const fit = fitted(labels);
  if (labels.length === 0 || Math.min(...labels.map((l) => l.size)) * fit.s >= MIN_LABEL_SIZE)
    return fit;
  return fitted([]);
}

/** The chart box placed with its labels' area at (`x`, `y`), and the labels as lines of the card. */
function placePlot(
  fit: PlotFit,
  plot: CardPlot,
  x: number,
  y: number,
  measure: Measure
): { rect: Rect; lines: CardLine[] } {
  const rect = { x: x + fit.dx, y: y + fit.dy, w: plot.box.w * fit.s, h: plot.box.h * fit.s };
  const lines = fit.labels.map((label): CardLine => {
    const r = run(
      label.text,
      {
        size: Math.round(label.size * fit.s),
        weight: label.weight,
        family: "body",
        tone: label.tone,
      },
      measure
    );
    return {
      runs: [r],
      x: Math.min(rect.x + label.x * fit.s, x + fit.w - r.width),
      y: rect.y + label.y * fit.s,
      width: r.width,
    };
  });
  return { rect, lines };
}

/**
 * The story's dots on the card: the formation's targets scaled from the slide's box into `rect`,
 * and every dot it sends to the sky on its star, as the field draws it.
 */
export function placeDots(input: CardBase, rect: Rect | null, scale: number): CardDot[] {
  const { dots, chapter, size } = input;
  const stars = makeStars(dots.length, STAR_SEED);
  const starAt = (i: number) => ({ x: stars[i]!.u * size.w, y: stars[i]!.v * size.h });
  let targets: ReturnType<Build> = [];
  if (input.plot && rect) {
    const ctx: BuildContext = {
      w: input.plot.box.w,
      h: input.plot.box.h,
      dots,
      days: input.days,
      range: input.range,
      skyAt: (i) => {
        const p = starAt(i);
        return { x: (p.x - rect.x) / scale, y: (p.y - rect.y) / scale };
      },
    };
    targets = input.plot.build(ctx);
  }
  const starFade = Math.max(0, 1 - CHAPTERS[chapter].sky.light * 1.25);
  const out: CardDot[] = [];
  dots.forEach((_, i) => {
    const t = targets[i];
    const dot: CardDot =
      t && rect
        ? { x: rect.x + t.x * scale, y: rect.y + t.y * scale, r: t.r * scale, c: t.c, a: t.a }
        : { ...starAt(i), r: stars[i]!.r * STAR_SIZE, c: "white", a: stars[i]!.a * starFade };
    if (dot.a < 0.01 || dot.x < 0 || dot.x > size.w || dot.y < 0 || dot.y > size.h) return;
    out.push(dot);
  });
  return out;
}

/** The card around its body: the top line, the wordmark, the chart's labels and the dots. */
function framed(
  input: CardBase,
  body: CardLine[],
  rect: Rect | null,
  scale: number,
  labels: CardLine[] = []
): CardLayout {
  const chrome = frame(input.title, input.chapter, input.measure, input.size);
  return {
    size: input.size,
    chapter: input.chapter,
    lines: [...chrome, ...body, ...labels],
    text: `${input.title}. ${spoken(body)}`,
    plot: rect,
    dots: [...placeDots(input, rect, scale), wordmarkDot(chrome)],
  };
}

/** A slide's words: the lead and the figures over the chart, and the figures under it. */
interface SlideWords {
  above: Block;
  below: Block;
  height: number;
}

/** The slide's note, set under its chart and its figures. */
function noteBlock(
  note: string | null | undefined,
  width: number,
  measure: Measure,
  type: number
): Block {
  if (!note) return emptyBlock();
  return paragraph([{ text: note, style: typed(NOTE, type) }], width, measure, {
    lineHeight: 1.3,
    maxLines: 6,
    scales: [1, 0.9, 0.8],
    align: "left",
  });
}

/**
 * A slide's words in `width`, the lead made smaller until they fit `space` if they alone overrun
 * it.
 */
function slideWords(
  text: CardText,
  note: string | null | undefined,
  width: number,
  space: number,
  measure: Measure,
  size: CardSize
): SlideWords {
  const figures = figureBlock(text.figures, width, measure, size.type);
  const under = noteBlock(note, width, measure, size.type);
  const words = (scales: readonly number[]): SlideWords => {
    const lead = leadBlock(text, width, measure, size.type, scales);
    const above = text.figureFirst ? stack([figures, lead], 24 * size.type) : lead;
    const below = stack(text.figureFirst ? [under] : [figures, under], size.gap);
    const height = above.height + (below.height > 0 ? size.gap + below.height : 0);
    return { above, below, height };
  };

  let set = words(LEAD_SCALES);
  for (const scale of LEAD_OVERRUN_SCALES) {
    if (set.height <= space) break;
    set = words([scale]);
  }
  return set;
}

/** Smaller body type, tried one by one when the words still overrun the card at its own type. */
const TYPE_OVERRUN_SCALES = [0.9, 0.8, 0.7, 0.6, 0.5];

/** `lay` at the card's type, then at each smaller type until its words fit `space`. */
function fitType<T extends { height: number }>(
  size: CardSize,
  space: number,
  lay: (size: CardSize) => T
): T {
  let set = lay(size);
  for (const scale of TYPE_OVERRUN_SCALES) {
    if (set.height <= space) break;
    set = lay({ ...size, type: size.type * scale });
  }
  return set;
}

/** The coda's words: the archetype's name, and the headline facts as rows. */
function summaryWords(
  summary: CardSummary,
  width: number,
  measure: Measure,
  size: CardSize
): { name: Block; facts: Block; height: number } {
  const type = size.type;
  const name = summary.archetype
    ? stack(
        [
          paragraph([{ text: summary.you, style: typed(OVER, type) }], width, measure, {
            lineHeight: 1.3,
            maxLines: 2,
            scales: [1],
            align: "center",
          }),
          (() => {
            const value = fitted(
              summary.archetype,
              typed({ size: 112, weight: 700, family: "body", tone: "accent" }, type),
              width,
              measure
            );
            return {
              lines: [
                {
                  runs: [value],
                  x: (width - value.width) / 2,
                  y: value.size * 0.8,
                  width: value.width,
                },
              ],
              height: value.size,
            };
          })(),
        ],
        10 * type
      )
    : emptyBlock();

  const rows: Block[] = summary.facts.slice(0, 5).map((fact) => {
    const value = fitted(
      fact.value,
      typed({ size: 52, weight: 700, family: "body", tone: "ink" }, type),
      width * 0.5,
      measure
    );
    const label = paragraph(
      [{ text: fact.label, style: typed({ ...LABEL, size: 40 }, type) }],
      width - value.width - 40 * type,
      measure,
      {
        lineHeight: 1.25,
        maxLines: 2,
        scales: [1, 0.85],
        align: "left",
      }
    );
    const height = Math.max(label.height, value.size);
    return {
      lines: [
        ...offset(label, 0, (height - label.height) / 2),
        {
          runs: [value],
          x: width - value.width,
          y: (height - value.size) / 2 + value.size * 0.8,
          width: value.width,
        },
      ],
      height,
    };
  });
  const facts = stack(rows, 30 * type);
  return { name, facts, height: stack([name, facts], size.gap).height };
}

/** A slide's card: its lead and key figure, its chart in the story's dots, the sky of its chapter. */
export function layoutSlideCard(input: SlideCardInput): CardLayout {
  const { size } = input;
  const inner = size.w - size.pad * 2;
  const space = size.bottom - size.top;
  // The chart only takes the room the words leave, so only the words alone can overrun the card.
  const set = fitType(size, space, (typed) =>
    slideWords(input.text, input.note, inner, space, input.measure, typed)
  );
  const { above, below } = set;
  const room = space - above.height - below.height - size.gap * 2;
  const fit = fitPlot(input.plot, { w: inner, h: room }, input.measure);
  const total = set.height + (fit ? size.gap + fit.h : 0);

  let y = size.top + Math.max(0, (space - total) / 2);
  const lines = offset(above, size.pad, y);
  y += above.height;
  let placed: ReturnType<typeof placePlot> | null = null;
  if (fit && input.plot) {
    y += size.gap;
    placed = placePlot(fit, input.plot, size.pad + (inner - fit.w) / 2, y, input.measure);
    y += fit.h;
  }
  if (below.height > 0) lines.push(...offset(below, size.pad, y + size.gap));
  return framed(input, lines, placed?.rect ?? null, fit?.s ?? 1, placed?.lines);
}

/** The coda's card: the year ring, the archetype and the story's headline facts. */
export function layoutSummaryCard(input: SummaryCardInput): CardLayout {
  const { size } = input;
  const inner = size.w - size.pad * 2;
  const space = size.bottom - size.top;
  const { name, facts } = fitType(size, space, (typed) =>
    summaryWords(input.summary, inner, input.measure, typed)
  );

  const room = space - name.height - facts.height - size.gap * 2;
  const fit = fitPlot(input.plot, { w: inner * 0.8, h: room }, input.measure);
  const total = (fit ? fit.h + size.gap : 0) + name.height + size.gap + facts.height;

  let y = size.top + Math.max(0, (space - total) / 2);
  let placed: ReturnType<typeof placePlot> | null = null;
  if (fit && input.plot) {
    placed = placePlot(fit, input.plot, (size.w - fit.w) / 2, y, input.measure);
    y += fit.h + size.gap;
  }
  const lines = offset(name, size.pad, y);
  y += name.height + size.gap;
  lines.push(...offset(facts, size.pad, y));
  return framed(input, lines, placed?.rect ?? null, fit?.s ?? 1, placed?.lines);
}

/**
 * A wide card, as the link preview: the words of a slide's or the coda's card on the left and its
 * chart on the right, each centred in the room between the top line and the mark. A card with no
 * chart sets its words across the whole width.
 */
export function layoutPreviewCard(input: SlideCardInput | SummaryCardInput): CardLayout {
  const { size, measure } = input;
  const inner = size.w - size.pad * 2;
  const space = size.bottom - size.top;
  const wordsW = Math.round(inner * PREVIEW_WORDS);
  const plotW = inner - wordsW - size.gap;
  const fit = fitPlot(input.plot, { w: plotW, h: space }, measure);
  const width = fit ? wordsW : inner;

  const body = fitType(size, space, (typed): Block => {
    if ("summary" in input) {
      const { name, facts } = summaryWords(input.summary, width, measure, typed);
      return stack([name, facts], size.gap);
    }
    // The preview is small where other sites show it: it leaves the note to the card.
    const { above, below } = slideWords(input.text, null, width, space, measure, typed);
    return stack([above, below], size.gap);
  });

  const lines = offset(body, size.pad, size.top + Math.max(0, (space - body.height) / 2));
  const placed =
    fit && input.plot
      ? placePlot(
          fit,
          input.plot,
          size.pad + wordsW + size.gap + (plotW - fit.w) / 2,
          size.top + (space - fit.h) / 2,
          measure
        )
      : null;
  return framed(input, lines, placed?.rect ?? null, fit?.s ?? 1, placed?.lines);
}

/** The calls a card makes on a 2D context. */
export type CardCanvas = Pick<
  CanvasRenderingContext2D,
  | "fillStyle"
  | "globalAlpha"
  | "font"
  | "textBaseline"
  | "textAlign"
  | "fillRect"
  | "beginPath"
  | "arc"
  | "fill"
  | "fillText"
  | "createLinearGradient"
  | "createRadialGradient"
  | "save"
  | "restore"
  | "translate"
  | "scale"
>;

const css = ([r, g, b]: Rgb, a = 1) => `rgb(${r | 0} ${g | 0} ${b | 0} / ${a})`;

function toneColour(tone: Tone, paints: Record<Paint, Rgb>): string {
  if (tone === "accent") return css(paints.accent);
  return tone === "muted" ? css(INK, MUTED_ALPHA) : css(INK);
}

/** The sky's gradient: top, then mid at this share of the height, then low at the bottom. */
const SKY_MID = 0.58;
/** The glow low on the horizon: an ellipse centred below the bottom edge of a card of `size`. */
const glowOf = ({ w, h }: CardSize) => ({
  x: w * 0.64,
  y: h * 1.06,
  rx: w * 0.95,
  ry: h * 0.42,
  fade: 0.65,
});
const glowAlpha = (light: number) => 0.45 + light * 0.55;
/**
 * The night blue laid over the sky, deeper toward the bottom, so white type holds its contrast on
 * the light chapters. A sky gets all of it from Growth's light up, and less the darker it is.
 */
const SCRIM: Rgb = [14, 21, 52];
const SCRIM_STOPS: readonly (readonly [number, number])[] = [
  [0, 0.5],
  [0.4, 0.5],
  [1, 0.7],
];
const scrimStrength = (light: number) => Math.min(1, light / 0.25);

function hexRgb(hex: string): Rgb {
  const channel = (at: number) => parseInt(hex.slice(at, at + 2), 16);
  return [channel(1), channel(3), channel(5)];
}

function scrimAlpha(t: number): number {
  for (let i = 1; i < SCRIM_STOPS.length; i++) {
    const [t0, a0] = SCRIM_STOPS[i - 1]!;
    const [t1, a1] = SCRIM_STOPS[i]!;
    if (t <= t1) return a0 + (a1 - a0) * ((t - t0) / (t1 - t0));
  }
  return SCRIM_STOPS[SCRIM_STOPS.length - 1]![1];
}

/** The colour {@link drawCard} paints the sky at one point of the card, as its contrast is checked. */
export function skyColourAt(chapter: ChapterId, size: CardSize, x: number, y: number): Rgb {
  const sky = CHAPTERS[chapter].sky;
  const t = Math.min(1, Math.max(0, y / size.h));
  const halo = glowOf(size);
  let c =
    t <= SKY_MID
      ? mixRgb(hexRgb(sky.top), hexRgb(sky.mid), t / SKY_MID)
      : mixRgb(hexRgb(sky.mid), hexRgb(sky.low), (t - SKY_MID) / (1 - SKY_MID));
  const d = Math.hypot(x - halo.x, (y - halo.y) * (halo.rx / halo.ry)) / halo.rx;
  c = mixRgb(c, hexRgb(sky.glow), Math.max(0, 1 - d / halo.fade) * glowAlpha(sky.light));
  return mixRgb(c, SCRIM, scrimAlpha(t) * scrimStrength(sky.light));
}

/** The chapter's sky: its gradient, the glow low on the horizon, and the scrim over both. */
function drawSky(g: CardCanvas, chapter: ChapterId, size: CardSize) {
  const sky = CHAPTERS[chapter].sky;
  const gradient = g.createLinearGradient(0, 0, 0, size.h);
  gradient.addColorStop(0, sky.top);
  gradient.addColorStop(SKY_MID, sky.mid);
  gradient.addColorStop(1, sky.low);
  g.fillStyle = gradient;
  g.globalAlpha = 1;
  g.fillRect(0, 0, size.w, size.h);

  g.save();
  const halo = glowOf(size);
  g.translate(halo.x, halo.y);
  g.scale(1, halo.ry / halo.rx);
  const glow = g.createRadialGradient(0, 0, 0, 0, 0, halo.rx);
  glow.addColorStop(0, sky.glow);
  glow.addColorStop(halo.fade, `${sky.glow}00`);
  g.globalAlpha = glowAlpha(sky.light);
  g.fillStyle = glow;
  g.fillRect(-halo.rx, -halo.rx, halo.rx * 2, halo.rx * 2);
  g.restore();

  const strength = scrimStrength(sky.light);
  if (strength <= 0) return;
  const scrim = g.createLinearGradient(0, 0, 0, size.h);
  for (const [at, alpha] of SCRIM_STOPS) scrim.addColorStop(at, css(SCRIM, alpha * strength));
  g.globalAlpha = 1;
  g.fillStyle = scrim;
  g.fillRect(0, 0, size.w, size.h);
}

/** Draws a laid-out card. `paints` are the theme's colours, as the dot field resolves them. */
export function drawCard(g: CardCanvas, layout: CardLayout, paints: Record<Paint, Rgb>) {
  drawSky(g, layout.chapter, layout.size);

  for (const dot of layout.dots) {
    g.globalAlpha = Math.min(1, dot.a);
    g.fillStyle = css(paints[dot.c] ?? INK);
    g.beginPath();
    g.arc(dot.x, dot.y, Math.max(0.6, dot.r), 0, Math.PI * 2);
    g.fill();
  }

  g.globalAlpha = 1;
  g.textBaseline = "alphabetic";
  g.textAlign = "left";
  for (const line of layout.lines) {
    let x = line.x;
    for (const r of line.runs) {
      g.font = fontOf(r);
      g.fillStyle = toneColour(r.tone, paints);
      g.fillText(r.text, x, line.y);
      x += r.width;
    }
  }
}
