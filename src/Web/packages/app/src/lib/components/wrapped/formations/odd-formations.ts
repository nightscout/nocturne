// Formations for the "Oddly specific" chapter: the clock, the habits, the cup and the heartbeats.
import type { WrappedClockReading } from "@nocturne/api-client";
import type { Build, Target } from "../engine/dot-field.svelte.js";
import type { Paint } from "../engine/paints.js";
import { TAU, paintOf, ringRadius } from "./formations.js";

/**
 * The day as a 24-hour clock with the readings that matched the time lit, each at its own minute
 * and value. `toMgdl` turns a match's displayed value back into the ring's scale. The other dots
 * stay faint at their own time and value.
 */
export const clockMatches =
  (matches: readonly WrappedClockReading[], toMgdl: (value: number) => number): Build =>
  ({ w, h, dots, range }) => {
    const R = Math.min(w, h) / 2;
    const lit = Math.min(matches.length, dots.length);
    const stride = lit > 0 ? Math.max(1, Math.floor(dots.length / lit)) : 1;
    const place = (minute: number, mgdl: number) => {
      const a = (minute / 1440) * TAU - Math.PI / 2;
      const rr = ringRadius(mgdl, R);
      return { x: w / 2 + Math.cos(a) * rr, y: h / 2 + Math.sin(a) * rr };
    };
    return dots.map((d, i): Target => {
      const k = i / stride;
      const match = i % stride === 0 && k < lit ? matches[k] : undefined;
      if (match) {
        const minute = match.minute ?? 0;
        return {
          ...place(minute, toMgdl(match.value ?? 0)),
          r: 3.2,
          c: "accent",
          a: 1,
          o: minute / 1440,
        };
      }
      return {
        ...place(d.minute, d.mgdl),
        r: 1.2,
        c: paintOf(d.mgdl, range),
        a: 0.22,
        o: d.minute / 1440,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  A dot histogram of amounts (carb entries by grams, doses by units). A dot stands for `per`
 *  amounts, rounded per column; the column holding the favourite is lit. */

export interface AmountScale {
  lo: number;
  hi: number;
  bin: number;
}

export const CARBS: AmountScale = { lo: 0, hi: 100, bin: 5 };
export const BOLUS_SIZES: AmountScale = { lo: 0, hi: 10, bin: 0.5 };

export const amountBin = (scale: AmountScale, v: number) => {
  const bins = Math.round((scale.hi - scale.lo) / scale.bin);
  return Math.max(0, Math.min(bins - 1, Math.floor((v - scale.lo) / scale.bin + 1e-9)));
};

/**
 * `amounts` may be an even sample of `total` entries (the API thins long lists); each column is
 * scaled back up to the whole before it is divided into dots of `per` entries.
 */
export const amountHistogram =
  (
    amounts: readonly number[],
    total: number,
    scale: AmountScale,
    favourite: number,
    per: number,
    paint: Paint
  ): Build =>
  ({ w, h, dots }) => {
    const bins = Math.round((scale.hi - scale.lo) / scale.bin);
    const colW = w / bins;
    const counts = new Array<number>(bins).fill(0);
    for (const v of amounts) counts[amountBin(scale, v)]!++;
    const whole = Math.max(total, amounts.length) / Math.max(1, amounts.length);
    const columns = counts.map((n) =>
      n > 0 ? Math.max(1, Math.round((n * whole) / Math.max(1, per))) : 0
    );
    const across = 2;
    const step = Math.min(colW / across, (h / Math.max(1, ...columns)) * across);
    const lit = amountBin(scale, favourite);
    const out: (Target | null)[] = dots.map(() => null);
    let i = 0;
    columns.forEach((n, b) => {
      for (let k = 0; k < n && i < dots.length; k++, i++) {
        const on = b === lit;
        out[i] = {
          x: b * colW + colW / 2 + ((k % across) - 0.5) * step,
          y: h - Math.floor(k / across) * step - step / 2,
          r: step * 0.38,
          c: on ? "accent" : paint,
          a: on ? 1 : 0.55,
          o: b / bins,
        };
      }
    });
    return out;
  };

/** Where an amount's column sits across the histogram, as a fraction of its width. */
export const amountX = (scale: AmountScale, v: number) =>
  (amountBin(scale, v) + 0.5) / Math.round((scale.hi - scale.lo) / scale.bin);

/* ------------------------------------------------------------------ */
/*  The year's insulin poured into the smallest everyday vessel that holds it, filled to the
 *  share of the vessel the millilitres take. The vessel is drawn straight-sided, so the height of
 *  the fill is that share. */

/** Everyday vessels by what they hold, in mL, smallest first. */
export const VESSELS = [
  { id: "teaspoon", ml: 5 },
  { id: "tablespoon", ml: 15 },
  { id: "espressoCup", ml: 60 },
  { id: "teacup", ml: 200 },
  { id: "mug", ml: 350 },
  { id: "teapot", ml: 1000 },
  { id: "kettle", ml: 1700 },
  { id: "bucket", ml: 10_000 },
] as const;

export type VesselId = (typeof VESSELS)[number]["id"];

/** The vessel for `ml` and the share of it filled, 0 to 1. Past the largest vessel, it is full. */
export function vesselFor(ml: number): { id: VesselId; ml: number; fill: number } {
  const vessel = VESSELS.find((v) => v.ml >= ml) ?? VESSELS[VESSELS.length - 1];
  return { id: vessel.id, ml: vessel.ml, fill: Math.max(0, Math.min(1, ml / vessel.ml)) };
}

/** The fill as a percent rounded to 5, and never 0 for some insulin. */
export function fillPercent(fill: number): number {
  if (fill <= 0) return 0;
  return Math.max(5, Math.min(100, Math.round((fill * 100) / 5) * 5));
}

/** The vessel's inside, in the unit square of its box. */
export const VESSEL = { left: 0.22, right: 0.78, top: 0.1, bottom: 0.94, across: 18 };

/** Rows of dots a full vessel holds: as many as the field has dots for, at most a square pitch. */
export function vesselRows(dotCount: number): number {
  const square = Math.floor(
    (VESSEL.bottom - VESSEL.top) / ((VESSEL.right - VESSEL.left) / VESSEL.across)
  );
  return Math.max(1, Math.min(square, Math.floor(dotCount / VESSEL.across)));
}

export const vessel =
  (fill: number): Build =>
  ({ w, h, dots }) => {
    const size = Math.min(w, h);
    const left = (w - size) / 2 + VESSEL.left * size;
    const bottom = (h - size) / 2 + VESSEL.bottom * size;
    const rows = vesselRows(dots.length);
    const pitchX = ((VESSEL.right - VESSEL.left) * size) / VESSEL.across;
    const pitchY = ((VESSEL.bottom - VESSEL.top) * size) / rows;
    const level = Math.max(0, Math.min(1, fill)) * rows;
    const filled = Math.min(dots.length, Math.round(level * VESSEL.across));
    return dots.map((_, i): Target | null => {
      if (i >= filled) return null;
      const row = Math.floor(i / VESSEL.across);
      return {
        x: left + (i % VESSEL.across) * pitchX + pitchX / 2,
        y: bottom - row * pitchY - pitchY / 2,
        r: Math.min(pitchX, pitchY) * 0.38,
        c: "insulin",
        a: 1,
        o: row / rows,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  One gap between two readings, filled with the heartbeats inside it: a dot per beat. */

export const heartbeats =
  (perReading: number): Build =>
  ({ w, h, dots }) => {
    const beats = Math.max(0, Math.min(Math.round(perReading), dots.length - 2));
    const rows = 6;
    const per = Math.max(2, Math.ceil(beats / rows));
    const rowH = h / (rows + 1);
    return dots.map((_, i): Target | null => {
      if (i === beats) return { x: 0, y: rowH * 0.2, r: 6, c: "range", a: 1, o: 0 };
      if (i === beats + 1) return { x: w, y: h - rowH * 0.2, r: 6, c: "range", a: 1, o: 1 };
      if (i > beats) return null;
      const row = Math.floor(i / per);
      const k = i % per;
      return {
        x: 14 + (k / (per - 1)) * (w - 28),
        y: rowH * (row + 1) - (k % 2 === 0 ? rowH * 0.22 : 0),
        r: 1.8,
        c: "accent",
        a: k % 2 === 0 ? 1 : 0.5,
        o: i / Math.max(1, beats),
      };
    });
  };
