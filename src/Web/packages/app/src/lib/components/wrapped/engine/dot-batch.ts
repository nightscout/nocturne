// What the dot field's draw loop keeps between frames, so a frame sets its fill style once per
// colour and alpha step, not once per dot, and builds no colour strings.
import { FADE_MS, FLIGHT_MS, type Flight, type Motion, type Rgb } from "./field.js";

/** Frame spacing for a field at rest: its twinkle and breathing are slow enough for 30 fps. */
export const RESTING_FRAME_MS = 1000 / 30;
/** Alpha steps a resting dot is drawn at; neighbouring alphas share one fill. */
export const ALPHA_STEPS = 20;

/** Ms after a formation starts when its last dot lands. */
export function settleAt(flights: readonly Flight[], motion: Motion): number {
  let last = 0;
  for (const flight of flights) last = Math.max(last, flight.delay);
  return last + (motion === "fade" ? FADE_MS : FLIGHT_MS);
}

export const rgbText = (c: Rgb) => `rgb(${c[0] | 0} ${c[1] | 0} ${c[2] | 0})`;

/**
 * Steps a flying dot's colour takes from its old colour to its new one; nearby mixes share one
 * fill.
 */
export const COLOUR_STEPS = 16;

/** The colours a formation's dots are drawn in, made once per formation. */
export interface FlightColours {
  colours: string[];
  /** Dot `i` at colour step `s` is drawn in `colours[index[i * (COLOUR_STEPS + 1) + s]]`. */
  index: Uint16Array;
}

/** Each dot's colour at every colour step of its flight; the last step is its colour at rest. */
export function flightColours(flights: readonly Flight[]): FlightColours {
  const colours: string[] = [];
  const seen = new Map<number, number>();
  const index = new Uint16Array(flights.length * (COLOUR_STEPS + 1));
  for (let i = 0; i < flights.length; i++) {
    const { from, to } = flights[i]!;
    for (let s = 0; s <= COLOUR_STEPS; s++) {
      const t = s / COLOUR_STEPS;
      const r = (from.c[0] + (to.c[0] - from.c[0]) * t) | 0;
      const g = (from.c[1] + (to.c[1] - from.c[1]) * t) | 0;
      const b = (from.c[2] + (to.c[2] - from.c[2]) * t) | 0;
      const key = (r << 16) | (g << 8) | b;
      let at = seen.get(key);
      if (at === undefined) {
        at = colours.length;
        colours.push(rgbText([r, g, b]));
        seen.set(key, at);
      }
      index[i * (COLOUR_STEPS + 1) + s] = at;
    }
  }
  return { colours, index };
}

/** Dot `i`'s colour, `mix` of the way from its old colour to its new one. */
export function colourAt({ index }: FlightColours, i: number, mix: number): number {
  return index[i * (COLOUR_STEPS + 1) + Math.round(mix * COLOUR_STEPS)] ?? 0;
}

/**
 * Dots grouped by colour and alpha step. The groups' arrays are kept and emptied each frame, so a
 * frame allocates nothing, and only the groups a frame used are emptied.
 */
export class DotBatches {
  #groups: number[][] = [];
  #used: number[] = [];

  reset(colours: number) {
    for (const g of this.#used) this.#groups[g]!.length = 0;
    this.#used.length = 0;
    const size = colours * ALPHA_STEPS;
    while (this.#groups.length < size) this.#groups.push([]);
  }

  /** Adds a dot. One below the first alpha step is not drawn. */
  add(colour: number, alpha: number, x: number, y: number, r: number) {
    const step = Math.min(ALPHA_STEPS, Math.round(alpha * ALPHA_STEPS));
    if (step < 1) return;
    const g = colour * ALPHA_STEPS + step - 1;
    const group = this.#groups[g]!;
    if (group.length === 0) this.#used.push(g);
    group.push(x, y, r);
  }

  /**
   * Each non-empty group, in colour then alpha order: its colour, its alpha and its dots as flat x,
   * y, r triples.
   */
  forEach(draw: (colour: number, alpha: number, xyr: readonly number[]) => void) {
    this.#used.sort((a, b) => a - b);
    for (const g of this.#used)
      draw(Math.floor(g / ALPHA_STEPS), ((g % ALPHA_STEPS) + 1) / ALPHA_STEPS, this.#groups[g]!);
  }
}
