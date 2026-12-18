// The shapes the story's dots take, one per chart. A dot is a reading, a day, a meal or a dose, and
// its place is that value on the chart's own scale. Formations only lay out: what a value means
// (which days were full, which readings matched) comes from the API. Glucose scales are mg/dL; the
// slides label them in the story's unit with the same constants.
import type { WrappedDay } from "@nocturne/api-client";
import type { Build, FieldDot, Target } from "../engine/dot-field.svelte.js";
import type { Paint } from "../engine/paints.js";
import { seeded } from "../engine/field.js";

export const TAU = Math.PI * 2;
const clamp01 = (t: number) => Math.max(0, Math.min(1, t));

/** Below this, a reading is very low; the consensus edge, whatever the person's range. */
export const VERY_LOW_MGDL = 54;
/** Above this, a reading is very high. */
export const VERY_HIGH_MGDL = 250;

export interface GlucoseRange {
  low: number;
  high: number;
}

/** The glucose band a reading falls in, against the person's range: the one colour helper. */
export function paintOf(mgdl: number, range: GlucoseRange): Paint {
  if (mgdl < VERY_LOW_MGDL) return "vlow";
  if (mgdl < range.low) return "low";
  if (mgdl <= range.high) return "range";
  if (mgdl <= VERY_HIGH_MGDL) return "high";
  return "vhigh";
}

/** A value to a fraction of a chart's height, bottom = 0. */
export const level = (v: number, lo: number, hi: number) => clamp01((v - lo) / (hi - lo));

const isNumber = (v: number | null | undefined): v is number =>
  typeof v === "number" && Number.isFinite(v);

/** The 0-based weekday of an ISO date, Monday = 0. */
export function weekdayOfIso(iso: string | undefined): number {
  const [y, m, d] = (iso ?? "").split("-").map(Number);
  if (!y || !m || !d) return 0;
  return (new Date(Date.UTC(y, m - 1, d)).getUTCDay() + 6) % 7;
}

/** The 0-based month and the day of the month of an ISO date. */
export function monthDayOfIso(iso: string | undefined): { month: number; date: number } {
  const [, m, d] = (iso ?? "").split("-").map(Number);
  return { month: (m ?? 1) - 1, date: d ?? 1 };
}

/**
 * The months of the window, in its order: each month's number, 1 to 12, and the day of the window
 * it starts on. The window need not start in January, so a chart of the year reads its months
 * here.
 */
export function windowMonths(days: readonly WrappedDay[]): { month: number; at: number }[] {
  return days.flatMap((day, at) => {
    const { month, date } = monthDayOfIso(day.date);
    return at === 0 || date === 1 ? [{ month: month + 1, at }] : [];
  });
}

/**
 * Which item each dot draws, for a chart with one dot per item (a day, a pair, a date). The dots
 * never come from an item's index, since the field holds four dots per day with data and the window
 * can hold many more days. `keep` names the items the chart draws; `first` names those it must not
 * lose. When the kept items outnumber the dots, the rest are thinned evenly across the window.
 * Items come back in their own order.
 */
export function dotItems(
  length: number,
  dotCount: number,
  keep: (i: number) => boolean = () => true,
  first: (i: number) => boolean = () => false
): (number | undefined)[] {
  const must: number[] = [];
  const rest: number[] = [];
  for (let i = 0; i < length; i++) {
    if (keep(i)) (first(i) ? must : rest).push(i);
  }
  const picked = must.slice(0, dotCount);
  const room = dotCount - picked.length;
  if (rest.length <= room) picked.push(...rest);
  else for (let k = 0; k < room; k++) picked.push(rest[Math.floor((k * rest.length) / room)]!);
  picked.sort((a, b) => a - b);
  return Array.from({ length: dotCount }, (_, k) => picked[k]);
}

/** A day the API has glucose for. */
export const hasData = (day: WrappedDay | undefined) =>
  !!day && (!!day.full || isNumber(day.tirPercent));

/** The smallest round number of things per dot that fits `total` things into `capacity` dots. */
export function perDot(total: number, capacity: number): number {
  const room = Math.max(1, capacity);
  for (let scale = 1; ; scale *= 10) {
    for (const step of [1, 2, 5]) {
      const per = step * scale;
      if (Math.ceil(total / per) <= room) return per;
    }
  }
}

/* ------------------------------------------------------------------ */
/*  The year as a ring: angle is the date, distance from the centre is glucose. */

export const RING = { inner: 0.4, outer: 0.98, lo: 36, hi: 288 };
export const ringRadius = (mgdl: number, R: number) =>
  R * (RING.inner + level(mgdl, RING.lo, RING.hi) * (RING.outer - RING.inner));

/**
 * `yearDays` is the length of the whole window, so the ring closes where the window ends. With
 * `fit`, the ring runs from the first dot to the last instead, with a day's gap where they meet: a
 * ring with no calendar ticks, which a month of data would otherwise leave as one short arc.
 */
export const yearRing =
  (yearDays: number, size = 1.5, fit = false): Build =>
  ({ w, h, dots, range }) => {
    const R = Math.min(w, h) / 2;
    const at = (d: FieldDot) => d.day + d.minute / 1440;
    const first = fit && dots.length ? Math.min(...dots.map(at)) : 0;
    const span = fit && dots.length ? Math.max(...dots.map(at)) - first + 1 : yearDays;
    return dots.map((d) => {
      const t = (at(d) - first) / span;
      const a = t * TAU - Math.PI / 2;
      const rr = ringRadius(d.mgdl, R);
      return {
        x: w / 2 + Math.cos(a) * rr,
        y: h / 2 + Math.sin(a) * rr,
        r: size,
        c: paintOf(d.mgdl, range),
        a: 0.92,
        o: t,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Sensors: one disc per sensor, holding the readings of its share of the year, in order. */

export const sensors =
  (count: number): Build =>
  ({ w, h, dots, range }) => {
    const out: (Target | null)[] = dots.map(() => null);
    if (count < 1 || dots.length === 0) return out;
    const columns = count > 36 ? 8 : 6;
    const rows = Math.ceil(count / columns);
    const cell = Math.min(w / columns, h / rows);
    const discR = cell * 0.44;
    const per = Math.max(1, Math.floor(dots.length / count));
    for (let s = 0; s < count; s++) {
      const cx = (s % columns) * cell + cell / 2 + (w - cell * columns) / 2;
      const cy = Math.floor(s / columns) * cell + cell / 2;
      for (let k = 0; k < per; k++) {
        const i = s * per + k;
        if (i >= dots.length) break;
        const rr = discR * Math.sqrt((k + 0.5) / per);
        const a = k * 2.39996;
        out[i] = {
          x: cx + Math.cos(a) * rr,
          y: cy + Math.sin(a) * rr,
          r: Math.max(1, discR / 9),
          c: paintOf(dots[i]!.mgdl, range),
          a: 0.95,
          o: s / count,
        };
      }
    }
    return out;
  };

/* ------------------------------------------------------------------ */
/*  Waffles: side-by-side columns of dots, each dot a fixed number of events. */

/** The most rows a waffle column holds before its dots get smaller than a slide can show. */
export const WAFFLE_ROWS = 22;

/**
 * Things per dot for a waffle: a round number that keeps the tallest column within `WAFFLE_ROWS`
 * and every column within the field's dots.
 */
export function wafflePer(totals: readonly number[], across: number, dotCount: number): number {
  const tallest = Math.max(0, ...totals);
  const all = totals.reduce((sum, n) => sum + n, 0);
  return Math.max(perDot(tallest, across * WAFFLE_ROWS), perDot(all, dotCount));
}

/**
 * Columns of `n` dots, `across` wide, filled from the bottom. A tall column shrinks every dot to
 * fit the box.
 */
export const waffles =
  (columns: { n: number; c: Paint; a?: number }[], across = 12): Build =>
  ({ w, h, dots }) => {
    const gap = w * 0.08;
    const colW = (w - gap * (columns.length - 1)) / columns.length;
    const rows = Math.max(1, ...columns.map((col) => Math.ceil(col.n / across)));
    const s = Math.min(colW / across, h / rows);
    const out: (Target | null)[] = dots.map(() => null);
    let i = 0;
    columns.forEach((col, ci) => {
      for (let k = 0; k < col.n && i < dots.length; k++, i++) {
        const x = ci * (colW + gap) + (colW - across * s) / 2 + (k % across) * s + s / 2;
        const y = h - Math.floor(k / across) * s - s / 2;
        out[i] = {
          x,
          y,
          r: s * 0.36,
          c: col.c,
          a: col.a ?? 1,
          o: ci * 0.3 + (k / Math.max(1, col.n)) * 0.7,
        };
      }
    });
    return out;
  };

/* ------------------------------------------------------------------ */
/*  Traces: one dot per five-minute sample along a line; a gap sends its dot to the sky. A trace
 *  longer than the field takes every n-th sample. */

export interface TraceOptions {
  /** Samples drawn faint, by index in `values`. */
  dim?: (k: number) => boolean;
  size?: number;
}

export function traceStride(length: number, dots: number): number {
  return Math.max(1, Math.ceil(length / Math.max(1, dots)));
}

export const trace =
  (
    values: readonly (number | null | undefined)[],
    lo: number,
    hi: number,
    opts: TraceOptions = {}
  ): Build =>
  ({ w, h, dots, range }) => {
    const stride = traceStride(values.length, dots.length);
    const last = Math.max(1, values.length - 1);
    return dots.map((_, i) => {
      const k = i * stride;
      if (k >= values.length) return null;
      const v = values[k];
      if (!isNumber(v)) return null;
      const dim = opts.dim?.(k) ?? false;
      return {
        x: (k / last) * w,
        y: h - level(v, lo, hi) * h,
        r: opts.size ?? 1.9,
        c: dim ? "white" : paintOf(v, range),
        a: dim ? 0.3 : 1,
        o: k / values.length,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  The calendar: one dot per day of the window, weeks across, Monday at the top. */

export function calendarGrid(days: readonly WrappedDay[], w: number, h: number) {
  const lead = weekdayOfIso(days[0]?.date);
  const weeks = Math.max(1, Math.ceil((days.length + lead) / 7));
  const cell = Math.min(w / weeks, h / 7);
  return { lead, weeks, cell, left: (w - cell * weeks) / 2, top: (h - cell * 7) / 2 };
}

export const calendar =
  (days: readonly WrappedDay[]): Build =>
  ({ w, h, dots }) => {
    const { lead, cell, left, top } = calendarGrid(days, w, h);
    const items = dotItems(
      days.length,
      dots.length,
      (i) => hasData(days[i]),
      (i) => !!days[i]!.full
    );
    return dots.map((_, k) => {
      const i = items[k];
      if (i === undefined) return null;
      const day = days[i]!;
      const slot = i + lead;
      const x = left + Math.floor(slot / 7) * cell + cell / 2;
      const y = top + (slot % 7) * cell + cell / 2;
      const o = i / days.length;
      return day.full
        ? { x, y, r: cell * 0.42, c: "accent", a: 1, o }
        : { x, y, r: cell * 0.2, c: "white", a: 0.14 + ((day.tirPercent ?? 0) / 100) * 0.3, o };
    });
  };

/* ------------------------------------------------------------------ */
/*  Swarms: one dot per day in its group's column, height is that day's time in range. */

export const SWARM = { lo: 20, hi: 100 };
export const swarm =
  (
    days: readonly WrappedDay[],
    groups: number,
    groupOf: (day: WrappedDay) => number,
    best: number
  ): Build =>
  ({ w, h, dots }) => {
    const random = seeded(groups * 31);
    const colW = w / groups;
    const items = dotItems(
      days.length,
      dots.length,
      (i) => isNumber(days[i]!.tirPercent),
      (i) => groupOf(days[i]!) === best
    );
    return dots.map((_, k) => {
      const i = items[k];
      const jitter = random() - 0.5;
      const day = i === undefined ? undefined : days[i];
      if (!day || !isNumber(day.tirPercent)) return null;
      const g = groupOf(day);
      const on = g === best;
      return {
        x: g * colW + colW / 2 + jitter * colW * 0.62,
        y: h - level(day.tirPercent, SWARM.lo, SWARM.hi) * h,
        r: on ? 2.3 : 1.7,
        c: on ? "accent" : "white",
        a: on ? 1 : 0.42,
        o: g / groups,
      };
    });
  };

/**
 * `month` is 1 to 12, as the API sends it. The columns stand in the window's order
 * (`windowMonths`).
 */
export function monthSwarm(days: readonly WrappedDay[], month: number): Build {
  const order = windowMonths(days).map((m) => m.month);
  return swarm(
    days,
    12,
    (d) => order.indexOf(monthDayOfIso(d.date).month + 1),
    order.indexOf(month)
  );
}

/** `weekday` is ISO, 1 (Monday) to 7. */
export const weekdaySwarm = (days: readonly WrappedDay[], weekday: number) =>
  swarm(days, 7, (d) => weekdayOfIso(d.date), weekday - 1);

/* ------------------------------------------------------------------ */
/*  The day as a clock: angle is the time of day, distance is glucose. */

export const dayClock =
  (hour: number): Build =>
  ({ w, h, dots, range }) => {
    const R = Math.min(w, h) / 2;
    return dots.map((d) => {
      const a = (d.minute / 1440) * TAU - Math.PI / 2;
      const rr = ringRadius(d.mgdl, R);
      const golden = Math.floor(d.minute / 60) === hour;
      return {
        x: w / 2 + Math.cos(a) * rr,
        y: h / 2 + Math.sin(a) * rr,
        r: golden ? 2.2 : 1.4,
        c: golden ? "gold" : paintOf(d.mgdl, range),
        a: golden ? 1 : 0.32,
        o: d.minute / 1440,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Every reading by time of day, the readings a test picks out made bright. */

export const DAY_SCATTER = { lo: 36, hi: 288 };
export const dayScatter =
  (picked: (day: number, minute: number) => boolean): Build =>
  ({ w, h, dots, range }) =>
    dots.map((d) => {
      const on = picked(d.day, d.minute);
      return {
        x: (d.minute / 1440) * w,
        y: h - level(d.mgdl, DAY_SCATTER.lo, DAY_SCATTER.hi) * h,
        r: on ? 1.9 : 1.4,
        c: on ? "accent" : paintOf(d.mgdl, range),
        a: on ? 1 : 0.22,
        o: d.minute / 1440,
      };
    });

/** Every reading across the year, the last 90 days of the window bright. */
export const yearScatter =
  (brightFrom: number): Build =>
  ({ w, h, dots, days, range }) =>
    dots.map((d) => {
      const on = d.day >= brightFrom;
      return {
        x: ((d.day + d.minute / 1440) / Math.max(1, days)) * w,
        y: h - level(d.mgdl, DAY_SCATTER.lo, DAY_SCATTER.hi) * h,
        r: on ? 1.7 : 1.3,
        c: on ? "accent" : paintOf(d.mgdl, range),
        a: on ? 1 : 0.25,
        o: d.day / Math.max(1, days),
      };
    });

/* ------------------------------------------------------------------ */
/*  Small multiples of the three hours after a meal. */

export const MEAL = { lo: 54, hi: 216 };
export const MEAL_GRID = { columns: 3, rows: 4 };
export const mealGrid =
  (curves: readonly (readonly (number | null | undefined)[])[], points = 22): Build =>
  ({ w, h, dots, range }) => {
    const { columns, rows } = MEAL_GRID;
    const cw = w / columns;
    const ch = h / rows;
    const out: (Target | null)[] = dots.map(() => null);
    let i = 0;
    const shown = curves.slice(0, columns * rows);
    shown.forEach((curve, ci) => {
      const ox = (ci % columns) * cw;
      const oy = Math.floor(ci / columns) * ch;
      for (let k = 0; k < points && i < dots.length; k++, i++) {
        const v = curve[Math.round((k / (points - 1)) * (curve.length - 1))];
        if (!isNumber(v)) continue;
        out[i] = {
          x: ox + cw * 0.08 + (k / (points - 1)) * cw * 0.84,
          y: oy + ch * 0.9 - level(v, MEAL.lo, MEAL.hi) * ch * 0.8,
          r: 1.7,
          c: paintOf(v, range),
          a: 1,
          o: ci / Math.max(1, shown.length),
        };
      }
    });
    return out;
  };

/* ------------------------------------------------------------------ */
/*  Pre-bolus: one dot per pre-bolused meal, at the minutes the insulin went in before the meal.
 *  The meal is at the right; a lead past the scale sits in its last column. */

export const BOLUS = { max: 60, bin: 2.5, across: 3 };
export const bolusLeadX = (minutes: number) => 1 - Math.min(minutes, BOLUS.max) / BOLUS.max;
export const bolusTiming =
  (leads: readonly number[]): Build =>
  ({ w, h, dots }) => {
    const bins = Math.round(BOLUS.max / BOLUS.bin);
    const colW = w / bins;
    const binOf = (m: number) =>
      Math.max(0, Math.min(bins - 1, bins - 1 - Math.floor(Math.max(0, m) / BOLUS.bin)));
    const placed = leads.slice(0, dots.length).map(binOf);
    const counts = new Array<number>(bins).fill(0);
    for (const b of placed) counts[b]!++;
    const across = BOLUS.across;
    const step = Math.min(colW / across, (h / Math.max(1, ...counts)) * across);
    const filled = new Array<number>(bins).fill(0);
    return dots.map((_, i) => {
      const b = placed[i];
      if (b === undefined) return null;
      const k = filled[b]!++;
      return {
        x: b * colW + colW / 2 + ((k % across) - (across - 1) / 2) * step,
        y: h - Math.floor(k / across) * step - step / 2,
        r: step * 0.4,
        c: "insulin",
        a: 1,
        o: b / bins,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Two curves: the three hours after a meal, with a walk and without. The scale fits the curves. */

export function walkScale(...curves: readonly (readonly (number | null | undefined)[])[]): {
  lo: number;
  hi: number;
} {
  const values = curves.flat().filter(isNumber);
  if (values.length === 0) return { lo: 72, hi: 216 };
  const step = 18;
  return {
    lo: Math.floor((Math.min(...values) - 9) / step) * step,
    hi: Math.ceil((Math.max(...values) + 9) / step) * step,
  };
}

export const walkCurves =
  (
    withWalk: readonly (number | null | undefined)[],
    without: readonly (number | null | undefined)[]
  ): Build =>
  ({ w, h, dots }) => {
    const { lo, hi } = walkScale(withWalk, without);
    const n = 64;
    const at = (curve: readonly (number | null | undefined)[], t: number) =>
      curve[Math.round(t * (curve.length - 1))];
    return dots.map((_, i) => {
      if (i >= n * 2) return null;
      const walked = i < n;
      const t = (i % n) / (n - 1);
      const v = at(walked ? withWalk : without, t);
      if (!isNumber(v)) return null;
      return {
        x: t * w,
        y: h - level(v, lo, hi) * h,
        r: walked ? 2.3 : 1.7,
        c: walked ? "accent" : "white",
        a: walked ? 1 : 0.45,
        o: t,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  The sky with some of its stars lit: one for each compression low slept through. */

export const litStars =
  (count: number): Build =>
  ({ dots, skyAt }) => {
    const lit = Math.min(count, dots.length);
    if (lit < 1) return dots.map(() => null);
    const stride = Math.max(1, Math.floor(dots.length / lit));
    const offset = Math.min(7, stride - 1);
    return dots.map((_, i) => {
      if (i % stride !== offset || Math.floor(i / stride) >= lit) return null;
      const { x, y } = skyAt(i);
      return { x, y, r: 3.4, c: "accent", a: 1, o: i / dots.length };
    });
  };

/* ------------------------------------------------------------------ */
/*  A waffle of 100 dots, one per percent of the time: the figure's share in its own colour,
 *  filled in rows from the bottom left so it reads as a level. */

export const waffle100 =
  (percent: number, focus: Paint): Build =>
  ({ w, h, dots }) => {
    const s = Math.min(w, h) / 10;
    const left = (w - s * 10) / 2;
    const lit = Math.round(Math.max(0, Math.min(100, percent)));
    return dots.map((_, i) => {
      if (i >= 100) return null;
      const on = i < lit;
      return {
        x: left + (i % 10) * s + s / 2,
        y: h - Math.floor(i / 10) * s - s / 2,
        r: s * 0.36,
        c: on ? focus : "white",
        a: on ? 1 : 0.25,
        o: i / 100,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Coming back: one dot per low, stacked by the minutes it took to come back up. */

export const BACK = { max: 90, bin: 5, across: 2 };
export const backX = (minutes: number) => Math.min(minutes, BACK.max) / BACK.max;
export const recoveries =
  (minutes: readonly number[]): Build =>
  ({ w, h, dots }) => {
    const bins = Math.round(BACK.max / BACK.bin);
    const colW = w / bins;
    const binOf = (m: number) => Math.max(0, Math.min(bins - 1, Math.floor(m / BACK.bin)));
    const placed = minutes.slice(0, dots.length).map(binOf);
    const counts = new Array<number>(bins).fill(0);
    for (const b of placed) counts[b]!++;
    const across = BACK.across;
    const step = Math.min(colW / across, (h / Math.max(1, ...counts)) * across);
    const filled = new Array<number>(bins).fill(0);
    return dots.map((_, i) => {
      const b = placed[i];
      if (b === undefined) return null;
      const k = filled[b]!++;
      return {
        x: b * colW + colW / 2 + ((k % across) - (across - 1) / 2) * step,
        y: h - Math.floor(k / across) * step - step / 2,
        r: step * 0.4,
        c: "range",
        a: 0.9,
        o: b / bins,
      };
    });
  };
