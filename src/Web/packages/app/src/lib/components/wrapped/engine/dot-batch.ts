// What the dot field's draw loop keeps between frames once every dot has landed, so a resting
// field costs one path per colour and alpha step, not one per dot.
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

/** Each resting dot's colour as an index into one list of colour strings, made once per formation. */
export function restingColours(flights: readonly Flight[]): { colours: string[]; index: Uint16Array } {
  const colours: string[] = [];
  const seen = new Map<string, number>();
  const index = new Uint16Array(flights.length);
  flights.forEach((flight, i) => {
    const text = rgbText(flight.to.c);
    let at = seen.get(text);
    if (at === undefined) {
      at = colours.length;
      colours.push(text);
      seen.set(text, at);
    }
    index[i] = at;
  });
  return { colours, index };
}

/**
 * Dots grouped by colour and alpha step. The groups' arrays are kept and emptied each frame, so a
 * frame at rest allocates nothing.
 */
export class DotBatches {
  #groups: number[][] = [];
  #colours = 0;

  reset(colours: number) {
    this.#colours = colours;
    const size = colours * ALPHA_STEPS;
    while (this.#groups.length < size) this.#groups.push([]);
    for (let g = 0; g < size; g++) this.#groups[g]!.length = 0;
  }

  /** Adds a dot. One below the first alpha step is not drawn. */
  add(colour: number, alpha: number, x: number, y: number, r: number) {
    const step = Math.min(ALPHA_STEPS, Math.round(alpha * ALPHA_STEPS));
    if (step < 1) return;
    this.#groups[colour * ALPHA_STEPS + step - 1]!.push(x, y, r);
  }

  /** Each non-empty group: its colour, its alpha and its dots as flat x, y, r triples. */
  forEach(draw: (colour: number, alpha: number, xyr: readonly number[]) => void) {
    const size = this.#colours * ALPHA_STEPS;
    for (let g = 0; g < size; g++) {
      const xyr = this.#groups[g]!;
      if (xyr.length > 0) draw(Math.floor(g / ALPHA_STEPS), ((g % ALPHA_STEPS) + 1) / ALPHA_STEPS, xyr);
    }
  }
}
