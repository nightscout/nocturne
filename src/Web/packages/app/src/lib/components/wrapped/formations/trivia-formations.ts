// Formations for values that never came up or came up in patterns, the milestone reading, and
// who gave the insulin.
import type {
  WrappedDay,
  WrappedFavouritePayload,
  WrappedNoonMidnightPair,
  WrappedSameValueRun,
} from "@nocturne/api-client";
import type { Build, Target } from "../engine/dot-field.svelte.js";
import { dotItems, level, monthDayOfIso, paintOf } from "./formations.js";

/* ------------------------------------------------------------------ */
/*  A histogram of the year's readings by value, in the story's unit. The heights are the API's
 *  counts; the dots are the sample, flown into the columns in order of value, so a column with
 *  readings always holds at least one dot while the dots last. Where the counts hold more values
 *  than a phone can show as columns of readable dots, a column holds several values next to each
 *  other. */

export interface FineScale {
  /** The first value on the scale, in the story's unit. */
  lo: number;
  /** The last value on the scale. */
  hi: number;
  /** Values per whole unit: 10 for 0.1 mmol/L, 1 for 1 mg/dL. */
  steps: number;
  /** Values per column; 1 when unset. */
  fold?: number;
}

/**
 * Readings per shown value over the whole year, as the favourite, never-seen and repeated-digits
 * payloads send them: `counts[k]` is for the value `histogramFrom + k * histogramStep`.
 */
export type YearCounts = Pick<
  WrappedFavouritePayload,
  "histogramFrom" | "histogramStep" | "counts"
>;

/** The most columns a histogram draws: at a phone's width, each column still holds a 3 px dot. */
export const MAX_COLUMNS = 40;
const FOLDS = [1, 2, 5, 10, 20, 50, 100];

const onStep = (v: number, steps: number) => Math.round(v * steps) / steps;
const foldOf = (scale: FineScale) => scale.fold ?? 1;
/** How many values the scale spans. */
const valuesOf = (scale: FineScale) => Math.round((scale.hi - scale.lo) * scale.steps) + 1;
/** Where value `v` falls, counted in values from `lo`. */
const indexOf = (scale: FineScale, v: number) => Math.round((v - scale.lo) * scale.steps);
const valueAt = (scale: FineScale, index: number) => scale.lo + index / scale.steps;
const columnsOf = (scale: FineScale) => Math.ceil(valuesOf(scale) / foldOf(scale));

/** One column per value, from `histogramFrom` to the last count: the values the API counted. */
export function valueScale(year: YearCounts | undefined, steps: number): FineScale {
  const step = year?.histogramStep || 1 / steps;
  const per = Math.round(1 / step);
  const lo = year?.histogramFrom ?? 0;
  const columns = Math.max(1, year?.counts?.length ?? 0);
  return { lo, hi: onStep(lo + (columns - 1) * step, per), steps: per };
}

/**
 * The scale of the counts the API sent, from `histogramFrom` to the last count. `steps` is the
 * unit's values per whole unit (10 or 1), for a payload without a step. With more values than
 * {@link MAX_COLUMNS}, a column holds several, edge to edge on round values; `centre` puts a value
 * in the middle of its column instead.
 */
export function countScale(
  year: YearCounts | undefined,
  steps: number,
  centre?: number
): FineScale {
  const scale = valueScale(year, steps);
  const first = Math.round(scale.lo * scale.steps);
  const last = Math.round(scale.hi * scale.steps);
  for (const fold of FOLDS) {
    const anchor =
      centre === undefined ? 0 : Math.round(centre * scale.steps) - Math.floor(fold / 2);
    const start = anchor - fold * Math.ceil((anchor - first) / fold);
    const columns = Math.ceil((last - start + 1) / fold);
    if (columns <= MAX_COLUMNS || fold === FOLDS.at(-1)) {
      if (fold === 1) return scale;
      return {
        lo: start / scale.steps,
        hi: (start + columns * fold - 1) / scale.steps,
        steps: scale.steps,
        fold,
      };
    }
  }
  return scale;
}

/**
 * One column per value for at most `columns` values around `centre`, inside the counts the API
 * sent: for a chart about one value, which a column of several would hide.
 */
export function windowScale(
  year: YearCounts | undefined,
  steps: number,
  centre: number,
  columns = MAX_COLUMNS
): FineScale {
  const scale = valueScale(year, steps);
  const count = valuesOf(scale);
  if (count <= columns) return scale;
  const start = Math.min(
    Math.max(0, indexOf(scale, centre) - Math.floor(columns / 2)),
    count - columns
  );
  const lo = onStep(valueAt(scale, start), scale.steps);
  return { lo, hi: onStep(lo + (columns - 1) / scale.steps, scale.steps), steps: scale.steps };
}

/** The ticks of `candidates` that fall on the scale. */
export const ticksOn = (scale: FineScale, candidates: readonly number[]) =>
  candidates.filter((v) => v >= scale.lo && v <= scale.hi);

/** The whole multiples of `every` on the scale. */
export function ticksEvery(scale: FineScale, every: number): number[] {
  const out: number[] = [];
  for (let k = Math.ceil(scale.lo / every - 1e-9); k * every <= scale.hi + 1e-9; k++)
    out.push(onStep(k * every, scale.steps));
  return out;
}

/** The readings of each value on the scale, from the API's counts. */
function valueCounts(scale: FineScale, year: YearCounts | undefined): number[] {
  const from = year?.histogramFrom ?? scale.lo;
  const step = year?.histogramStep || 1 / scale.steps;
  const counts = year?.counts ?? [];
  return Array.from(
    { length: valuesOf(scale) },
    (_, k) => counts[Math.round((valueAt(scale, k) - from) / step)] ?? 0
  );
}

/** The readings each column of `scale` holds, from the API's counts. */
export function columnCounts(scale: FineScale, year: YearCounts | undefined): number[] {
  const fold = foldOf(scale);
  const out = new Array<number>(columnsOf(scale)).fill(0);
  valueCounts(scale, year).forEach((c, k) => (out[Math.floor(k / fold)]! += c));
  return out;
}

/**
 * Dots per column for `budget` dots, in proportion to the counts, with at least one for every
 * column with readings and never more dots than readings. With fewer dots than such columns, the
 * tallest get one.
 */
export function columnQuotas(counts: readonly number[], budget: number): number[] {
  const out = counts.map(() => 0);
  const seen = counts.flatMap((c, b) => (c > 0 ? [b] : []));
  if (seen.length === 0 || budget <= 0) return out;
  if (seen.length >= budget) {
    for (const b of [...seen].sort((x, y) => counts[y]! - counts[x]! || x - y).slice(0, budget))
      out[b] = 1;
    return out;
  }
  const total = seen.reduce((sum, b) => sum + counts[b]!, 0);
  const dots = Math.min(budget, total);
  const ideal = (b: number) => (counts[b]! / total) * dots;
  for (const b of seen) out[b] = Math.max(1, Math.floor(ideal(b)));
  let left = dots - out.reduce((sum, m) => sum + m, 0);
  const byRemainder = [...seen].sort((x, y) => (ideal(y) % 1) - (ideal(x) % 1) || x - y);
  for (const b of byRemainder) {
    if (left <= 0) break;
    if (out[b]! < counts[b]!) {
      out[b]!++;
      left--;
    }
  }
  while (left < 0) {
    const fullest = seen.reduce((best, b) => (out[b]! > out[best]! ? b : best), seen[0]!);
    if (out[fullest]! <= 1) break;
    out[fullest]!--;
    left++;
  }
  return out;
}

/**
 * `toMgdl` turns a column's middle value back to mg/dL, for its colour. A column that holds one of
 * the `lit` values is drawn bright: all of it for `"column"`, or for `"readings"` only the share of
 * its dots that the lit values' readings make of its count, from the bottom.
 */
export const countHistogram =
  (
    scale: FineScale,
    year: YearCounts | undefined,
    toMgdl: (value: number) => number,
    lit: readonly number[] = [],
    lights: "column" | "readings" = "column"
  ): Build =>
  ({ w, h, dots, range }) => {
    const fold = foldOf(scale);
    const bins = columnsOf(scale);
    const perValue = valueCounts(scale, year);
    const counts = columnCounts(scale, year);
    const quotas = columnQuotas(counts, dots.length);
    const most = Math.max(1, ...counts);
    const colW = (w * fold) / valuesOf(scale);
    const r = Math.max(0.6, Math.min(3, colW * 0.42));
    const litReadings = new Array<number>(bins).fill(0);
    for (const v of new Set(lit)) {
      const k = indexOf(scale, v);
      if (k >= 0 && k < perValue.length) litReadings[Math.floor(k / fold)]! += perValue[k]!;
    }
    const litDots = quotas.map((m, b) => {
      if (litReadings[b]! <= 0 || m === 0) return 0;
      if (lights === "column") return m;
      return Math.min(m, Math.max(1, Math.round((m * litReadings[b]!) / counts[b]!)));
    });
    const anyLit = litDots.some((m) => m > 0);
    const slots = quotas.flatMap((m, b) => Array.from({ length: m }, () => b));
    const byValue = dots
      .map((d, i) => ({ mgdl: d.mgdl, i }))
      .sort((a, b) => a.mgdl - b.mgdl || a.i - b.i);
    const filled = new Array<number>(bins).fill(0);
    const out: (Target | null)[] = dots.map(() => null);
    slots.forEach((b, j) => {
      const i = byValue[Math.floor(((j + 0.5) * dots.length) / slots.length)]!.i;
      const k = filled[b]!++;
      const top = (counts[b]! / most) * h;
      const bright = k < litDots[b]!;
      out[i] = {
        x: (b + 0.5) * colW,
        y: h - ((k + 0.5) / quotas[b]!) * top,
        r: bright ? Math.min(r * 1.5, colW * 0.6) : r,
        c: bright ? "accent" : paintOf(toMgdl(valueAt(scale, b * fold + (fold - 1) / 2)), range),
        a: bright ? 1 : anyLit ? 0.35 : 0.85,
        o: b / bins,
      };
    });
    return out;
  };

/** Where value `v` sits across a histogram of `scale`, as a fraction of its width. */
export const fineX = (scale: FineScale, v: number) => (indexOf(scale, v) + 0.5) / valuesOf(scale);

/** The middle of the column that holds value `v`, as a fraction of the histogram's width. */
export const columnX = (scale: FineScale, v: number) =>
  ((Math.floor(indexOf(scale, v) / foldOf(scale)) + 0.5) * foldOf(scale)) / valuesOf(scale);

/** Labels closer than this, as a fraction of the chart's width, run together on a phone. */
const LABEL_GAP = 0.09;

/**
 * Each label over the column that holds its value, on a second row where it is too close to the
 * last.
 */
export function columnLabels(
  scale: FineScale,
  values: readonly number[]
): { value: number; x: number; raised: boolean }[] {
  const out: { value: number; x: number; raised: boolean }[] = [];
  for (const value of ticksOn(scale, values)) {
    const x = columnX(scale, value);
    const last = out.at(-1);
    out.push({ value, x, raised: !!last && !last.raised && x - last.x < LABEL_GAP });
  }
  return out;
}

/* ------------------------------------------------------------------ */
/*  The year as a month-by-date grid: a row per month, a column per date, a dot per day of the
 *  window. Lit are the days the API matched: a reading showed the date as day.month. */

export const dateGrid = (w: number, h: number) => {
  const cell = Math.min(w / 31, h / 12);
  return { cell, left: (w - cell * 31) / 2, top: (h - cell * 12) / 2 };
};

export const dateMatch =
  (days: readonly WrappedDay[], matched: readonly number[]): Build =>
  ({ w, h, dots }) => {
    const { cell, left, top } = dateGrid(w, h);
    const lit = new Set(matched);
    const items = dotItems(days.length, dots.length, undefined, (i) => lit.has(days[i]!.day ?? i));
    return dots.map((_, k): Target | null => {
      const i = items[k];
      if (i === undefined) return null;
      const day = days[i]!;
      const { month, date } = monthDayOfIso(day.date);
      const x = left + (date - 1) * cell + cell / 2;
      const y = top + month * cell + cell / 2;
      const o = (date - 1) / 31;
      return lit.has(day.day ?? i)
        ? { x, y, r: cell * 0.4, c: "accent", a: 1, o }
        : { x, y, r: cell * 0.14, c: "white", a: month > 8 ? 0.12 : 0.3, o };
    });
  };

/* ------------------------------------------------------------------ */
/*  Five in a row: the year by time of day, faint, with each run of equal readings drawn as a
 *  bright dash of five at its time and value. */

export const FIVE = { lo: 36, hi: 252, dash: 5 };
export const fiveInARow =
  (runs: readonly WrappedSameValueRun[], toMgdl: (value: number) => number): Build =>
  ({ w, h, dots }) => {
    const shown = Math.min(runs.length, Math.floor((dots.length * 0.6) / FIVE.dash));
    const gap = Math.max(2.4, w / 150);
    const placed = runs.slice(0, shown).map((run, k) => ({
      x: ((run.minute ?? 0) / 1440) * w,
      y: h - level(toMgdl(run.value ?? 0), FIVE.lo, FIVE.hi) * h,
      first: k === 0,
    }));
    return dots.map((d, i): Target | null => {
      const run = Math.floor(i / FIVE.dash);
      if (run < shown) {
        const p = placed[run]!;
        return {
          x: p.x + (i % FIVE.dash) * gap,
          y: p.y,
          r: p.first ? 2.3 : 1.8,
          c: "accent",
          a: 1,
          o: 0.3 + (p.x / w) * 0.7,
        };
      }
      return {
        x: (d.minute / 1440) * w,
        y: h - level(d.mgdl, FIVE.lo, FIVE.hi) * h,
        r: 1.1,
        c: "white",
        a: 0.16,
        o: (d.minute / 1440) * 0.3,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Who gave the insulin, hour by hour: each column is one hour, its dots split between the loop
 *  (bottom) and you (top) by the API's share. An hour with no insulin stays empty. */

export const sharedWork =
  (hourlyLoopShare: readonly (number | null | undefined)[]): Build =>
  ({ w, h, dots }) => {
    const across = 3;
    const perCol = Math.max(across, Math.floor(dots.length / 24 / across) * across);
    const rows = perCol / across;
    const colW = w / 24;
    const step = Math.min((colW * 0.8) / across, h / rows);
    return dots.map((_, i): Target | null => {
      const hour = Math.floor(i / perCol);
      if (hour >= 24) return null;
      const share = hourlyLoopShare[hour];
      if (typeof share !== "number") return null;
      const k = i % perCol;
      const loop = k < Math.round((perCol * share) / 100);
      return {
        x: hour * colW + colW / 2 + ((k % across) - (across - 1) / 2) * step,
        y: h - Math.floor(k / across) * step - step / 2,
        r: step * 0.4,
        c: loop ? "basal" : "white",
        a: 0.95,
        o: hour / 24,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Noon against midnight: a dot per day, placed by its 00:00 reading (across) and its 12:00
 *  reading (up). The days the API matched sit on the diagonal and are lit. */

export const NOON = { lo: 54, hi: 252 };
export const noonMidnight =
  (pairs: readonly WrappedNoonMidnightPair[], matchedDays: readonly number[]): Build =>
  ({ w, h, dots }) => {
    const side = Math.min(w, h);
    const left = (w - side) / 2;
    const top = (h - side) / 2;
    const match = new Set(matchedDays);
    const items = dotItems(pairs.length, dots.length, undefined, (i) =>
      match.has(pairs[i]!.day ?? -1)
    );
    return dots.map((_, k): Target | null => {
      const i = items[k];
      if (i === undefined) return null;
      const p = pairs[i]!;
      const on = match.has(p.day ?? -1);
      return {
        x: left + level(p.midnightMgdl ?? 0, NOON.lo, NOON.hi) * side,
        y: top + side - level(p.noonMgdl ?? 0, NOON.lo, NOON.hi) * side,
        r: on ? 3 : 1.7,
        c: on ? "accent" : "white",
        a: on ? 1 : 0.35,
        o: i / pairs.length,
      };
    });
  };
