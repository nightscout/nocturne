/** The parts of the field, by their `data-part`. */
export const BAR_PARTS = [
  "leading",
  "title",
  "status",
  "value",
  "unit",
  "arrow",
  "word",
  "detail",
  "age",
] as const;
export type BarPart = (typeof BAR_PARTS)[number];

/** Where a part stands, in pixels from the top left of the field, or of the bar. */
export interface PartBox {
  x: number;
  y: number;
  width: number;
  height: number;
}

export type PartBoxes = Partial<Record<BarPart, PartBox>>;

export interface FieldShape {
  width: number;
  /** The field at its full height and the bar that it becomes. */
  height: number;
  barHeight: number;
  /** How much wider than the field the bar is, to the left. */
  grow: number;
  /** The parts at the full height, from the top left of the field. */
  full: PartBoxes;
  /** The parts in the bar, from its top and the left of the field. */
  bar: PartBoxes;
}

/** How a part is moved from where the page lays it out at the full height of the field. */
export interface PartMove {
  x: number;
  y: number;
  scale: number;
  opacity: number;
}

export type PartMoves = Partial<Record<BarPart, PartMove>>;

const clamp = (value: number) => Math.max(0, Math.min(1, value));
/** Eased from 0 to 1. */
const ease = (value: number) => {
  const v = clamp(value);
  return v * v * (3 - 2 * v);
};
const between = (from: number, to: number, share: number) => from + (to - from) * share;

/** How much of the extra width the bar has on the way, once the field is low enough for it. */
export const grownShare = ({ height, barHeight }: FieldShape, hidden: number) =>
  clamp((hidden / (height - barHeight) - 0.55) / 0.3);

/**
 * A control stays in its corner, for it has to be in reach at every step, and goes no lower than
 * the field: the bar can be less high than the corner and the control.
 */
export const inCorner = ({ height, full: { leading } }: FieldShape, hidden: number): PartMove => ({
  x: 0,
  y: leading ? Math.min(hidden, height - leading.y - leading.height) : hidden,
  scale: 1,
  opacity: 1,
});

/** Free space, in pixels, between two parts that are on their way. */
const GAP = 10;

/**
 * The parts on their way to the bar, for a field of which `hidden` pixels have gone under the top.
 * The range word and the age stay on the lower edge until they fit beside the value, so each can be
 * read, and none covers another, at every step.
 */
export function movingParts(shape: FieldShape, hidden: number): PartMoves {
  const { width, height, barHeight, grow, full, bar } = shape;
  const visible = height - hidden;
  const share = clamp(hidden / (height - barHeight));
  const moves: PartMoves = {};
  /** What the bar still has to grow, by which its parts are not at the left yet. */
  const notGrown = grow * (1 - grownShare(shape, hidden));
  const place = (part: BarPart, x: number, y: number, scale: number) => {
    const from = full[part]!;
    moves[part] = { x: x - from.x, y: hidden + y - from.y, scale, opacity: 1 };
  };
  const shrink = ease(share / 0.92);
  if (full.leading) moves.leading = inCorner(shape, hidden);

  for (const part of ["title", "status", "detail"] as const)
    if (full[part]) moves[part] = { x: 0, y: 0, scale: 1, opacity: clamp(1 - share * 5) };

  /** Where the word has to end: before the age, else at the margin. */
  let wordEnd = width - (full.word?.x ?? 0) + GAP;
  if (full.age && bar.age) {
    const scale = between(1, bar.age.width / full.age.width, shrink);
    const ageWidth = full.age.width * scale;
    const right = between(
      full.age.x + full.age.width,
      bar.age.x + bar.age.width,
      ease(share / 0.3)
    );
    const fromEdge = height - full.age.y;
    wordEnd = right - ageWidth;
    place("age", wordEnd, between(visible - fromEdge, bar.age.y, ease((share - 0.6) / 0.4)), scale);
  }

  const { word, value } = full;
  const wordScale = word && bar.word ? between(1, bar.word.width / word.width, shrink) : 1;
  let wordTop = visible;
  if (word) {
    const line = full.age ?? full.detail;
    // Down to the line that the change leaves, so that the value has room above the word.
    const down = line ? line.y + line.height - (word.y + word.height) : 0;
    wordTop = visible - (height - word.y) + down * ease((share - 0.05) / 0.35);
    wordTop += word.height * (1 - wordScale);
  }

  if (!value || !bar.value) return moves;
  const barScale = bar.value.width / value.width;
  const valueTop = between(value.y, bar.value.y, shrink);
  const room = (wordTop - 12 - valueTop) / value.height;
  let scale = between(1, barScale, shrink);
  if (share < 0.85) scale = Math.min(scale, Math.max(barScale, room));
  const valueLeft = between(value.x, bar.value.x + notGrown, ease(share / 0.3));
  place("value", valueLeft, valueTop, scale);

  const valueBottom = valueTop + value.height * scale;
  let right = valueLeft + value.width * scale;
  const middle = (valueTop + valueBottom) / 2;
  const { unit, arrow } = full;
  // Beside the value on one line, which both are before they go down to its middle.
  const down = ease((share - 0.7) / 0.2);
  const unitScale = unit && bar.unit ? between(1, bar.unit.width / unit.width, shrink) : 1;
  const unitTop = unit ? valueTop + (unit.y - value.y) * scale : 0;
  const arrowScale = arrow && bar.arrow ? between(1, bar.arrow.width / arrow.width, shrink) : 1;
  const arrowTop = arrow ? valueBottom - (value.y + value.height - arrow.y) * arrowScale : 0;
  const gapAfter = (part: PartBox, before: PartBox) => part.x - (before.x + before.width);

  if (unit && bar.unit) {
    const gap = between(gapAfter(unit, value), gapAfter(bar.unit, bar.value), shrink);
    const height = unit.height * unitScale;
    place("unit", right + gap, between(unitTop, middle - height / 2, down), unitScale);
    right += gap + unit.width * unitScale;
  }
  if (arrow && bar.arrow) {
    const height = arrow.height * arrowScale;
    const beside = valueLeft + value.width * scale + gapAfter(arrow, value);
    const after = right + gapAfter(bar.arrow, bar.unit ?? bar.value);
    // Under the unit only as long as the value is high enough for the two.
    const room = unit ? arrowTop - unitTop - unit.height * unitScale : Infinity;
    const across = Math.max(ease((share - 0.3) / 0.4), ease((14 - room) / 12));
    const x = between(beside, after, across);
    place("arrow", x, between(arrowTop, middle - height / 2, down), arrowScale);
    right = Math.max(right, x + arrow.width * arrowScale);
  }

  if (word && bar.word) {
    const width = word.width * wordScale;
    const goal = Math.max(bar.word.x + notGrown, right + GAP);
    const across = Math.max(ease((share - 0.6) / 0.27), ease((11 - (wordTop - valueBottom)) / 10));
    const x = Math.min(
      between(word.x, goal, across),
      Math.max(Math.min(word.x, bar.word.x + notGrown), wordEnd - GAP - width)
    );
    place("word", x, between(wordTop, bar.word.y, ease((share - 0.8) / 0.2)), wordScale);
  }
  return moves;
}

/** Which parts are in the bar already, for a reader who asks for no motion. */
export interface Switched {
  value: boolean;
  word: boolean;
}

/**
 * Without motion the field scrolls away as any content, and a part changes over to the bar as it
 * reaches the top: the value with its unit and arrow first, then the word and the age.
 */
export function switchedParts({ height, barHeight, full }: FieldShape, hidden: number): Switched {
  const { word, value, leading } = full;
  const last = hidden >= height - barHeight || (!!word && word.y - hidden <= barHeight + 6);
  const free = Math.max(14, leading ? leading.y + leading.height : 0);
  return { word: last, value: last || (!!value && value.y - hidden <= free) };
}

/** The value with its unit and arrow in the bar, above the word and the age that are not yet. */
export function valueInBar(shape: FieldShape, hidden: number): PartMoves {
  const { full, bar, grow } = shape;
  const moves: PartMoves = {};
  if (full.leading) moves.leading = inCorner(shape, hidden);
  for (const part of ["value", "unit", "arrow"] as const) {
    const from = full[part];
    const to = bar[part];
    if (!from || !to) continue;
    moves[part] = {
      x: to.x + grow - from.x,
      y: hidden + to.y - from.y,
      scale: to.width / from.width,
      opacity: 1,
    };
  }
  return moves;
}
