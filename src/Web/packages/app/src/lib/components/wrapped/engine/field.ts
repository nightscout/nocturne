// The dot field's motion, free of the DOM: where each dot is at a moment of its flight.

export type Rgb = [number, number, number];

/** How a dot moves to its next place: along a curve, or (reduced motion) out and back in. */
export type Motion = "fly" | "fade";

export const FLIGHT_MS = 1000;
/** The spread of set-off times across a formation, by each target's `o`. */
export const STAGGER_MS = 480;
/** A little more spread, per dot, so dots with one `o` do not leave as a block. */
export const JITTER_MS = 140;
export const FADE_MS = 700;

export interface DotState {
  x: number;
  y: number;
  r: number;
  c: Rgb;
  a: number;
}

export interface Flight {
  from: DotState;
  to: DotState;
  /** The quadratic Bezier control point. */
  cx: number;
  cy: number;
  delay: number;
  /** The dot rests on its star: it twinkles and fades as the sky lightens. */
  sky: boolean;
}

/** A dot's own resting place and character, made once per story. */
export interface Star {
  /** 0..1 across the viewport. */
  u: number;
  /** 0..1 down the viewport; stars keep to the upper two thirds. */
  v: number;
  r: number;
  a: number;
  twinkle: number;
  /** -1..1: which way this dot's flights bow. */
  ctrlX: number;
  ctrlY: number;
  /** 0..1 */
  jitter: number;
  /** Seconds per twinkle and breath. */
  period: number;
}

export function seeded(seed: number): () => number {
  let x = seed % 2147483647 || 1;
  return () => ((x = (x * 16807) % 2147483647) - 1) / 2147483646;
}

export function makeStars(count: number, seed: number): Star[] {
  const random = seeded(seed);
  return Array.from({ length: count }, () => ({
    u: random(),
    v: random() ** 1.35 * 0.66,
    r: 0.45 + random() ** 2.2 * 1.25,
    a: 0.22 + random() * 0.6,
    twinkle: random() * Math.PI * 2,
    ctrlX: random() * 2 - 1,
    ctrlY: random() * 2 - 1,
    jitter: random(),
    period: 2.6 + random() * 3.4,
  }));
}

const clamp01 = (t: number) => Math.max(0, Math.min(1, t));

/** Cubic ease in and out. */
export function ease(t: number): number {
  return t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2;
}

export function bezier(a: number, control: number, b: number, t: number): number {
  return (1 - t) * (1 - t) * a + 2 * (1 - t) * t * control + t * t * b;
}

export function mixRgb(a: Rgb, b: Rgb, t: number): Rgb {
  return [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t];
}

/** When a dot sets off, in ms after the formation starts. A fade starts every dot at once. */
export function flightDelay(order: number | undefined, jitter: number, motion: Motion): number {
  if (motion === "fade") return 0;
  return clamp01(order ?? jitter) * STAGGER_MS + jitter * JITTER_MS;
}

/** How far through its flight a dot is, 0 to 1, `elapsed` ms after the formation started. */
export function flightProgress(flight: Flight, elapsed: number, motion: Motion): number {
  const length = motion === "fade" ? FADE_MS : FLIGHT_MS;
  return clamp01((elapsed - flight.delay) / length);
}

/**
 * Where a flying dot is drawn. A flight bows through its control point and takes on the new
 * colour as it goes; a fade dims the dot where it was, then brings it up where it goes.
 */
export function stateAt(flight: Flight, elapsed: number, motion: Motion): DotState {
  const t = flightProgress(flight, elapsed, motion);
  const { from, to } = flight;
  if (motion === "fade") {
    if (t < 0.5) return { ...from, a: from.a * (1 - t * 2) };
    return { ...to, a: to.a * (t * 2 - 1) };
  }
  const e = ease(t);
  return {
    x: bezier(from.x, flight.cx, to.x, e),
    y: bezier(from.y, flight.cy, to.y, e),
    r: from.r + (to.r - from.r) * e,
    c: mixRgb(from.c, to.c, e),
    a: from.a + (to.a - from.a) * e,
  };
}

/** A flight from where a dot is to its next place, bowing further the further it goes. */
export function planFlight(
  from: DotState,
  to: DotState,
  star: Star,
  viewport: { w: number; h: number },
  order: number | undefined,
  sky: boolean,
  motion: Motion,
): Flight {
  const bend = Math.min(1, Math.hypot(to.x - from.x, to.y - from.y) / 300);
  return {
    from,
    to,
    cx: (from.x + to.x) / 2 + star.ctrlX * viewport.w * 0.22 * bend,
    cy: (from.y + to.y) / 2 + star.ctrlY * viewport.h * 0.14 * bend,
    delay: flightDelay(order, star.jitter, motion),
    sky,
  };
}

/** The registration that draws a slide: the newest one made for it, as a slide re-renders. */
export function latestFor<R extends { slide: object }>(regs: readonly R[], slide: object): R | undefined {
  for (let i = regs.length - 1; i >= 0; i--) {
    if (regs[i]!.slide === slide) return regs[i];
  }
  return undefined;
}
