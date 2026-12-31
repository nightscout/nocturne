/** A part of the field, by its `data-part`. */
export type BarPart =
  | "title"
  | "status"
  | "value"
  | "unit"
  | "arrow"
  | "word"
  | "detail"
  | "age"
  | "leading";

/** Where a part stands, in pixels from the top left of the field, or of the bar. */
export interface PartBox {
  x: number;
  y: number;
  width: number;
  height: number;
}

export type PartBoxes = Partial<Record<BarPart, PartBox>>;

export interface FieldShape {
  /** The field at its full height and the bar that it becomes. */
  height: number;
  barHeight: number;
  /** The parts at the full height, from the top left of the field. */
  full: PartBoxes;
  /** The parts in the bar, from the top left of the field's width in it. */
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

/** Free space, in pixels, between two parts that are on their way. */
const GAP = 10;

/**
 * The parts on their way to the bar, for a field of which `hidden` pixels have gone under the top.
 * The range word and the age stay on the lower edge until they fit beside the value, so each can be
 * read, and none covers another, at every step.
 */
export function movingParts(
  { height, barHeight, full, bar }: FieldShape,
  hidden: number
): PartMoves {
  const visible = height - hidden;
  const share = clamp(hidden / (height - barHeight));
  const moves: PartMoves = {};
  const place = (part: BarPart, x: number, y: number, scale: number) => {
    const from = full[part]!;
    moves[part] = { x: x - from.x, y: hidden + y - from.y, scale, opacity: 1 };
  };
  const shrink = ease(share / 0.92);

  for (const part of ["title", "status", "detail"] as const)
    if (full[part]) moves[part] = { x: 0, y: 0, scale: 1, opacity: clamp(1 - share * 5) };

  let ageLeft = Infinity;
  if (full.age && bar.age) {
    const scale = between(1, bar.age.height / full.age.height, shrink);
    const width = full.age.width * scale;
    const right = between(
      full.age.x + full.age.width,
      bar.age.x + bar.age.width,
      ease(share / 0.3)
    );
    const fromEdge = height - full.age.y;
    ageLeft = right - width;
    place("age", ageLeft, between(visible - fromEdge, bar.age.y, ease((share - 0.6) / 0.4)), scale);
  }

  const { word, value } = full;
  const wordScale = word && bar.word ? between(1, bar.word.height / word.height, shrink) : 1;
  let wordTop = visible;
  if (word) {
    const line = full.age ?? full.detail;
    // Down to the line that the change leaves, so that the value has room above the word.
    const down = line ? line.y + line.height - (word.y + word.height) : 0;
    wordTop = visible - (height - word.y) + down * ease(share / 0.35);
    wordTop += word.height * (1 - wordScale);
  }

  if (!value || !bar.value) return moves;
  const barScale = bar.value.height / value.height;
  const valueTop = between(value.y, bar.value.y, shrink);
  const room = (wordTop - 12 - valueTop) / value.height;
  let scale = between(1, barScale, shrink);
  if (share < 0.85) scale = Math.min(scale, Math.max(barScale, room));
  const valueLeft = between(value.x, bar.value.x, ease(share / 0.45));
  place("value", valueLeft, valueTop, scale);

  let right = valueLeft + value.width * scale;
  const middle = valueTop + (value.height * scale) / 2;
  if (full.unit && bar.unit) {
    const unitScale = between(1, bar.unit.height / full.unit.height, shrink);
    const gap = between(
      full.unit.x - (value.x + value.width),
      bar.unit.x - (bar.value.x + bar.value.width),
      shrink
    );
    const x = right + gap;
    const y = between(
      valueTop + (full.unit.y - value.y) * scale,
      middle - (full.unit.height * unitScale) / 2,
      ease((share - 0.5) / 0.45)
    );
    place("unit", x, y, unitScale);
    right = x + full.unit.width * unitScale;
  }
  if (full.arrow && bar.arrow) {
    const arrowScale = between(1, bar.arrow.height / full.arrow.height, shrink);
    const beside = valueLeft + value.width * scale + (full.arrow.x - (value.x + value.width));
    const before = bar.unit ?? bar.value;
    const after = right + (bar.arrow.x - (before.x + before.width));
    const x = between(beside, after, ease((share - 0.3) / 0.4));
    const bottom = valueTop + value.height * scale;
    const fromBottom = value.y + value.height - full.arrow.y;
    const y = between(
      bottom - fromBottom * arrowScale,
      middle - (full.arrow.height * arrowScale) / 2,
      ease((share - 0.35) / 0.45)
    );
    place("arrow", x, y, arrowScale);
    right = Math.max(right, x + full.arrow.width * arrowScale);
  }

  if (word && bar.word) {
    const width = word.width * wordScale;
    const goal = Math.max(bar.word.x, right + GAP);
    const x = Math.min(
      between(word.x, goal, ease((share - 0.6) / 0.27)),
      Math.max(Math.min(word.x, bar.word.x), ageLeft - GAP - width)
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
  const word =
    hidden >= height - barHeight ||
    (full.word !== undefined && full.word.y - hidden <= barHeight + 6);
  return { word, value: word || (full.value !== undefined && hidden >= full.value.y - 14) };
}

const FIRST: readonly BarPart[] = ["value", "unit", "arrow"];
const LAST: readonly BarPart[] = ["word", "age"];

export function switchedMoves(shape: FieldShape, hidden: number): PartMoves {
  const { full, bar } = shape;
  const switched = switchedParts(shape, hidden);
  const moves: PartMoves = {};
  const toBar = (part: BarPart) => {
    const from = full[part];
    const to = bar[part];
    if (!from || !to) return;
    moves[part] = {
      x: to.x - from.x,
      y: hidden + to.y - from.y,
      scale: to.height / from.height,
      opacity: 1,
    };
  };
  if (switched.value) FIRST.forEach(toBar);
  if (switched.word) LAST.forEach(toBar);
  if (switched.word)
    for (const part of ["title", "status", "detail"] as const)
      if (full[part]) moves[part] = { x: 0, y: 0, scale: 1, opacity: 0 };
  return moves;
}
