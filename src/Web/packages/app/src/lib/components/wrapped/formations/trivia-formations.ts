// Formations for values that never came up or came up in patterns, the milestone reading, and
// who gave the insulin.
import type { WrappedDay, WrappedNoonMidnightPair, WrappedSameValueRun } from "@nocturne/api-client";
import type { Build, Target } from "../engine/dot-field.svelte.js";
import { dotItems, level, monthDayOfIso, paintOf } from "./formations.js";

/* ------------------------------------------------------------------ */
/*  A histogram of the whole year to the finest step the unit shows (0.1 mmol/L or 1 mg/dL): a
 *  column per value from `lo` to `hi`, in the story's unit, as tall as the readings that showed
 *  that value. The heights are the API's counts; the dots are the sample, flown into the columns
 *  in order of value, so a column with readings always holds at least one dot while the dots
 *  last. `steps` is how many columns a whole unit spans (10 or 1). */

export interface FineScale {
  lo: number;
  hi: number;
  steps: number;
}

/** Readings per shown value over the whole year: `counts[k]` is for the value `from + k * step`. */
export interface ValueCounts {
  from: number;
  step: number;
  counts: readonly number[];
}

const columnsOf = (scale: FineScale) => Math.round((scale.hi - scale.lo) * scale.steps) + 1;
const columnOf = (scale: FineScale, v: number) => Math.round((v - scale.lo) * scale.steps);
const valueOf = (scale: FineScale, column: number) => scale.lo + column / scale.steps;

/** The readings each column of `scale` holds, from the API's counts. */
export function columnCounts(scale: FineScale, data: ValueCounts): number[] {
  const step = data.step > 0 ? data.step : 1 / scale.steps;
  return Array.from({ length: columnsOf(scale) }, (_, b) => data.counts[Math.round((valueOf(scale, b) - data.from) / step)] ?? 0);
}

/**
 * Dots per column for `budget` dots, in proportion to the counts, with at least one for every
 * column with readings and never more dots than readings. With fewer dots than such columns,
 * the tallest get one.
 */
export function columnQuotas(counts: readonly number[], budget: number): number[] {
  const out = counts.map(() => 0);
  const seen = counts.flatMap((c, b) => (c > 0 ? [b] : []));
  if (seen.length === 0 || budget <= 0) return out;
  if (seen.length >= budget) {
    for (const b of [...seen].sort((x, y) => counts[y]! - counts[x]! || x - y).slice(0, budget)) out[b] = 1;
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
 * `shown` turns a dot's mg/dL into the story's unit, for a payload without counts; `toMgdl` turns
 * a column's value back, for its colour. `lit` values are drawn bright.
 */
export const countHistogram =
  (
    scale: FineScale,
    payload: ApiHistogram | undefined,
    shown: (mgdl: number) => number,
    toMgdl: (value: number) => number,
    lit: readonly number[] = [],
  ): Build =>
  ({ w, h, dots, range }) => {
    const bins = columnsOf(scale);
    const counts = columnCounts(scale, valueCounts(payload, scale, dots, shown));
    const quotas = columnQuotas(counts, dots.length);
    const most = Math.max(1, ...counts);
    const colW = w / bins;
    const r = Math.max(0.6, Math.min(3, colW * 0.42));
    const on = new Set(lit.map((v) => columnOf(scale, v)));
    const slots = quotas.flatMap((m, b) => Array.from({ length: m }, () => b));
    const byValue = dots.map((d, i) => ({ mgdl: d.mgdl, i })).sort((a, b) => a.mgdl - b.mgdl || a.i - b.i);
    const filled = new Array<number>(bins).fill(0);
    const out: (Target | null)[] = dots.map(() => null);
    slots.forEach((b, j) => {
      const i = byValue[Math.floor(((j + 0.5) * dots.length) / slots.length)]!.i;
      const k = filled[b]!++;
      const top = (counts[b]! / most) * h;
      const bright = on.has(b);
      out[i] = {
        x: b * colW + colW / 2,
        y: h - ((k + 0.5) / quotas[b]!) * top,
        r: bright ? r * 1.5 : r,
        c: bright ? "accent" : paintOf(toMgdl(valueOf(scale, b)), range),
        a: bright ? 1 : on.size ? 0.3 : 0.85,
        o: b / bins,
      };
    });
    return out;
  };

/** The histogram fields of the favourite, never-seen and repeated-digits payloads. */
export interface ApiHistogram {
  /** The shown value of `counts[0]`, in the story's unit. */
  histogramFrom?: number;
  /** 0.1 mmol/L or 1 mg/dL. */
  histogramStep?: number;
  counts?: number[];
}

/**
 * The year's counts as the API sends them on a payload, or, from a server that does not send
 * them, a tally of the sample in the story's unit.
 */
export function valueCounts(
  payload: ApiHistogram | undefined,
  scale: FineScale,
  sample: readonly { mgdl: number }[],
  shown: (mgdl: number) => number,
): ValueCounts {
  if (payload?.counts?.length && payload.histogramFrom !== undefined && payload.histogramStep) {
    return { from: payload.histogramFrom, step: payload.histogramStep, counts: payload.counts };
  }
  const counts = new Array<number>(columnsOf(scale)).fill(0);
  for (const d of sample) {
    const b = columnOf(scale, shown(d.mgdl));
    if (b >= 0 && b < counts.length) counts[b]!++;
  }
  return { from: scale.lo, step: 1 / scale.steps, counts };
}

/** Where value `v` sits across a fine histogram, as a fraction of its width. */
export const fineX = (scale: FineScale, v: number) => (columnOf(scale, v) + 0.5) / columnsOf(scale);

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
    const items = dotItems(pairs.length, dots.length, undefined, (i) => match.has(pairs[i]!.day ?? -1));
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
