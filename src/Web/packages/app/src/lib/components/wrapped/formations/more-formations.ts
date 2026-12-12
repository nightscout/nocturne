// Formations for the typical day, sleep, the loop's night, the tower, the walk and the time zones.
import type { WrappedNightChange, WrappedTrip } from "@nocturne/api-client";
import type { Build, Target } from "../engine/dot-field.svelte.js";
import { seeded } from "../engine/field.js";
import { dotItems, level, paintOf } from "./formations.js";

const isNumber = (v: number | null | undefined): v is number =>
  typeof v === "number" && Number.isFinite(v);

/* ------------------------------------------------------------------ */
/*  The most typical day: the year by time of day, faint, with that one day drawn through it. */

export const TYPICAL = { lo: 36, hi: 288 };
export const typicalDay =
  (values: readonly (number | null | undefined)[]): Build =>
  ({ w, h, dots }) => {
    const n = Math.min(values.length, Math.floor(dots.length / 2));
    const last = Math.max(1, values.length - 1);
    return dots.map((d, i): Target | null => {
      if (i < n) {
        const v = values[i];
        if (!isNumber(v)) return null;
        return {
          x: (i / last) * w,
          y: h - level(v, TYPICAL.lo, TYPICAL.hi) * h,
          r: 2,
          c: "accent",
          a: 1,
          o: 0.4 + (i / values.length) * 0.6,
        };
      }
      return {
        x: (d.minute / 1440) * w,
        y: h - level(d.mgdl, TYPICAL.lo, TYPICAL.hi) * h,
        r: 1.3,
        c: "white",
        a: 0.2,
        o: (d.minute / 1440) * 0.4,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Hour by hour: each column holds that hour's readings by value, so a narrow column is a calm
 *  hour. Sleep is shaded by the slide; the calmest hour is picked out. */

export const HOURS = { lo: 36, hi: 288 };
export const hourColumns =
  (calmest: number): Build =>
  ({ w, h, dots, range }) => {
    const random = seeded(24);
    const colW = w / 24;
    return dots.map((d) => {
      const hour = Math.floor(d.minute / 60);
      const on = hour === calmest;
      return {
        x: hour * colW + colW / 2 + (random() - 0.5) * colW * 0.55,
        y: h - level(d.mgdl, HOURS.lo, HOURS.hi) * h,
        r: on ? 2 : 1.3,
        c: on ? "accent" : paintOf(d.mgdl, range),
        a: on ? 1 : 0.45,
        o: hour / 24,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  The loop's busiest night: the night's glucose, with every change the loop made under it, up
 *  for more insulin and down for less. */

export const NIGHT = { lo: 54, hi: 216, changesTop: 0.78, minutes: 540 };
export const busyNight =
  (values: readonly (number | null | undefined)[], changes: readonly WrappedNightChange[]): Build =>
  ({ w, h, dots, range }) => {
    const random = seeded(94);
    const out: (Target | null)[] = dots.map(() => null);
    const readings = Math.min(values.length, dots.length);
    const last = Math.max(1, values.length - 1);
    for (let k = 0; k < readings; k++) {
      const v = values[k];
      if (!isNumber(v)) continue;
      const t = k / last;
      out[k] = {
        x: t * w,
        y: h * NIGHT.changesTop - level(v, NIGHT.lo, NIGHT.hi) * h * NIGHT.changesTop,
        r: 2,
        c: paintOf(v, range),
        a: 1,
        o: t,
      };
    }
    const strip = h * (1 - NIGHT.changesTop);
    changes.slice(0, Math.max(0, dots.length - readings)).forEach((change, k) => {
      const t = Math.max(0, Math.min(1, (change.minute ?? 0) / NIGHT.minutes));
      out[readings + k] = {
        x: t * w,
        y: h - strip / 2 + (change.up ? -1 : 1) * strip * (0.12 + random() * 0.3),
        r: 1.8,
        c: "basal",
        a: 0.95,
        o: t,
      };
    });
    return out;
  };

/* ------------------------------------------------------------------ */
/*  The readings stacked into a tower, to scale against a landmark. Every dot is the same share. */

export const towerTop = (metres: number, landmarkMetres: number) =>
  Math.max(metres, landmarkMetres) * 1.15;
export const tower =
  (metres: number, scaleTop: number, across = 20): Build =>
  ({ w, h, dots, range }) => {
    const rows = Math.max(1, Math.ceil(dots.length / across));
    const towerH = (metres / scaleTop) * h;
    const step = towerH / rows;
    const left = (w - across * step) / 2;
    return dots.map((d, i) => ({
      x: left + (i % across) * step + step / 2,
      y: h - Math.floor(i / across) * step - step / 2,
      r: step * 0.42,
      c: paintOf(d.mgdl, range),
      a: 0.95,
      o: i / dots.length,
    }));
  };

/* ------------------------------------------------------------------ */
/*  The walk: one dot per day with a step count along the route, placed by distance walked so
 *  far, sized by that day's steps. */

export const trailAt = (t: number) => ({
  x: 0.06 + 0.88 * t,
  y: 0.88 - 0.76 * t + Math.sin(t * Math.PI * 2) * 0.1,
});
export const walkTrail =
  (daily: readonly (number | null | undefined)[]): Build =>
  ({ w, h, dots }) => {
    const total = daily.reduce<number>((sum, s) => sum + (s ?? 0), 0);
    if (total <= 0) return dots.map(() => null);
    const most = Math.max(1, ...daily.filter(isNumber));
    const walkedBy: number[] = [];
    daily.reduce<number>((sum, s, i) => (walkedBy[i] = sum + (s ?? 0)), 0);
    const items = dotItems(daily.length, dots.length, (i) => isNumber(daily[i]));
    return dots.map((_, k): Target | null => {
      const i = items[k];
      if (i === undefined) return null;
      const steps = daily[i] ?? 0;
      const p = trailAt(walkedBy[i]! / total);
      const share = Math.sqrt(steps / most);
      return {
        x: p.x * w,
        y: p.y * h,
        r: 1.2 + share * 2.4,
        c: share > 0.75 ? "accent" : "white",
        a: 0.45 + share * 0.55,
        o: i / daily.length,
      };
    });
  };

/* ------------------------------------------------------------------ */
/*  Time zones: the year left to right, a row for each zone; each day's readings sit in the zone
 *  you were in. */

export const zoneYear =
  (zones: readonly string[], home: string, trips: readonly WrappedTrip[]): Build =>
  ({ w, h, dots, days, range }) => {
    const rowH = h / Math.max(1, zones.length);
    const random = seeded(9);
    const zoneOf = (day: number) =>
      trips.find((t) => day >= (t.fromDay ?? 0) && day <= (t.toDay ?? -1))?.zone ?? home;
    return dots.map((d) => {
      const zone = zoneOf(d.day);
      const row = Math.max(0, zones.indexOf(zone));
      const away = zone !== home;
      return {
        x: ((d.day + d.minute / 1440) / Math.max(1, days)) * w,
        y: row * rowH + rowH / 2 + (random() - 0.5) * rowH * 0.5,
        r: away ? 1.9 : 1.2,
        c: paintOf(d.mgdl, range),
        a: away ? 1 : 0.5,
        o: d.day / Math.max(1, days),
      };
    });
  };
