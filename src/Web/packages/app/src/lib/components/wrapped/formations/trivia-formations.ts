// Formations for values that never came up or came up in patterns, the milestone reading, and
// who gave the insulin.
import type { WrappedDay, WrappedNoonMidnightPair, WrappedSameValueRun } from "@nocturne/api-client";
import type { Build, Target } from "../engine/dot-field.svelte.js";
import { level, monthDayOfIso, paintOf } from "./formations.js";

/* ------------------------------------------------------------------ */
/*  A histogram to the finest step the unit shows: 0.1 mmol/L or 1 mg/dL. `lo`, `hi` and `lit`
 *  are in the story's unit and `shown` turns a dot's mg/dL into it; `steps` is how many columns a
 *  whole unit spans (10 or 1). Readings outside `lo`..`hi` go back to the sky. */

export interface FineScale {
  lo: number;
  hi: number;
  steps: number;
}

const columnsOf = (scale: FineScale) => Math.round((scale.hi - scale.lo) * scale.steps) + 1;
const columnOf = (scale: FineScale, v: number) => Math.round((v - scale.lo) * scale.steps);

export const fineHistogram =
  (scale: FineScale, shown: (mgdl: number) => number, lit: readonly number[] = []): Build =>
  ({ w, h, dots, range }) => {
    const bins = columnsOf(scale);
    const colW = w / bins;
    const placed = dots.map((d) => {
      const b = columnOf(scale, shown(d.mgdl));
      return b < 0 || b >= bins ? null : b;
    });
    const counts = new Array<number>(bins).fill(0);
    for (const b of placed) if (b !== null) counts[b]!++;
    const step = Math.min(colW, h / Math.max(1, ...counts));
    const filled = new Array<number>(bins).fill(0);
    const on = new Set(lit.map((v) => columnOf(scale, v)));
    const r = Math.min(colW, step) * 0.42;
    return dots.map((d, i): Target | null => {
      const b = placed[i];
      if (b === null || b === undefined) return null;
      const k = filled[b]!++;
      const bright = on.has(b);
      return {
        x: b * colW + colW / 2,
        y: h - k * step - step / 2,
        r: bright ? r * 1.5 : r,
        c: bright ? "accent" : paintOf(d.mgdl, range),
        a: bright ? 1 : on.size ? 0.3 : 0.85,
        o: b / bins,
      };
    });
  };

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
    return dots.map((_, i): Target | null => {
      const day = days[i];
      if (!day) return null;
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
    return dots.map((_, i): Target | null => {
      const p = pairs[i];
      if (!p) return null;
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
