// How the dots make way for the mouse, free of the DOM.

/** How near the mouse a dot is pushed, in px. */
export const PUSH_RADIUS = 80;
/** How far a dot under the mouse is pushed, in px. */
export const PUSH_DISTANCE = 40;
/** How much further while the left button is held down. */
export const PRESSED_PUSH = 3;
/** How fast a dot takes its push and lets go of it, as shares of the way per frame at 60 fps. */
const TAKE_RATE = 0.15;
const LET_GO_RATE = 0.06;
/** A dot this near its own place, in px, is back on it. */
const HOME = 0.05;

/** The mouse over the story, in the viewport's px. */
export interface Mouse {
  x: number;
  y: number;
  pressed: boolean;
}

/** How far each dot is pushed from the place it has or flies to. */
export class Push {
  readonly #x: Float64Array;
  readonly #y: Float64Array;
  #displaced = false;

  constructor(count: number) {
    this.#x = new Float64Array(count);
    this.#y = new Float64Array(count);
  }

  /** Whether the last frame left a dot off its own place. */
  get displaced(): boolean {
    return this.#displaced;
  }

  /** Whether a frame has anything to do: the mouse to make way for, or a dot to bring back. */
  startFrame(mouse: Mouse | undefined): boolean {
    const busy = !!mouse || this.#displaced;
    this.#displaced = false;
    return busy;
  }

  /**
   * Moves `at`, dot `i`'s own place, by its push after `seconds` more. The push is judged from the
   * dot's own place, so a pushed dot does not drift back under the mouse.
   */
  apply(i: number, at: { x: number; y: number }, mouse: Mouse | undefined, seconds: number) {
    let toX = 0;
    let toY = 0;
    let rate = LET_GO_RATE;
    if (mouse) {
      const dx = at.x - mouse.x;
      const dy = at.y - mouse.y;
      const distance = Math.hypot(dx, dy);
      if (distance < PUSH_RADIUS) {
        const far =
          (1 - distance / PUSH_RADIUS) * PUSH_DISTANCE * (mouse.pressed ? PRESSED_PUSH : 1);
        // Straight away from the mouse has no direction for a dot right under it: up will do.
        toX = distance > 0 ? (dx / distance) * far : 0;
        toY = distance > 0 ? (dy / distance) * far : -far;
        rate = TAKE_RATE;
      }
    }
    const share = 1 - Math.exp(-rate * 60 * seconds);
    let x = this.#x[i]! + (toX - this.#x[i]!) * share;
    let y = this.#y[i]! + (toY - this.#y[i]!) * share;
    if (toX === 0 && toY === 0 && Math.hypot(x, y) < HOME) x = y = 0;
    this.#x[i] = x;
    this.#y[i] = y;
    if (x !== 0 || y !== 0) this.#displaced = true;
    at.x += x;
    at.y += y;
  }
}
