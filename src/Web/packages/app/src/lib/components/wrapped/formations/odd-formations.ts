// Formations for the "Oddly specific" chapter: the clock, the habits, the cup and the heartbeats.
import type { WrappedClockReading } from "@nocturne/api-client";
import type { Build, Paint, Target } from "../engine/dot-field.svelte.js";
import { TAU, paintOf, ringRadius } from "./formations.js";

/**
 * The day as a 24-hour clock with the readings that matched the time lit, each at its own
 * minute and value. `toMgdl` turns a match's displayed value back into the ring's scale. The
 * other dots stay faint at their own time and value.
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
        return { ...place(minute, toMgdl(match.value ?? 0)), r: 3.2, c: "accent", a: 1, o: minute / 1440 };
      }
      return { ...place(d.minute, d.mgdl), r: 1.2, c: paintOf(d.mgdl, range), a: 0.22, o: d.minute / 1440 };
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

export const amountHistogram =
  (amounts: readonly number[], scale: AmountScale, favourite: number, per: number, paint: Paint): Build =>
  ({ w, h, dots }) => {
    const bins = Math.round((scale.hi - scale.lo) / scale.bin);
    const colW = w / bins;
    const counts = new Array<number>(bins).fill(0);
    for (const v of amounts) counts[amountBin(scale, v)]!++;
    const columns = counts.map((n) => (n > 0 ? Math.max(1, Math.round(n / Math.max(1, per))) : 0));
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
/*  The year's insulin poured into a cup, in the unit square of its box: `count` dots fill it from
 *  the bottom. */

export const CUP = { top: 0.12, bottom: 0.94, topHalf: 0.46, bottomHalf: 0.34, centre: 0.42 };
export const teacup =
  (count: number): Build =>
  ({ w, h, dots }) => {
    const n = Math.min(count, dots.length);
    const size = Math.min(w, h);
    const left = (w - size) / 2;
    const top = (h - size) / 2;
    const halfAt = (v: number) =>
      CUP.topHalf + (CUP.bottomHalf - CUP.topHalf) * ((v - CUP.top) / (CUP.bottom - CUP.top)) ** 1.8;
    const points: [number, number][] = [];
    let step = 0.03;
    for (let tries = 0; tries < 14; tries++) {
      points.length = 0;
      let row = 0;
      for (let v = CUP.bottom - step / 2; v > CUP.top; v -= step * 0.87, row++) {
        const half = halfAt(v) - 0.02;
        for (let u = CUP.centre - half + (row % 2) * step * 0.5; u < CUP.centre + half; u += step) points.push([u, v]);
      }
      if (points.length >= n) break;
      step *= 0.94;
    }
    return dots.map((_, i) => {
      const p = points[i];
      if (!p || i >= n) return null;
      return { x: left + p[0] * size, y: top + p[1] * size, r: step * size * 0.38, c: "insulin", a: 1, o: 1 - p[1] };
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
