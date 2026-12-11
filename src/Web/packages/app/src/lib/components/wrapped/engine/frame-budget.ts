// Whether the page keeps up with the dot field. A device that cannot draws a cheaper field for the
// rest of the story rather than going back and forth.

/** The average frame time, in ms, above which a frame is over budget. */
export const FRAME_BUDGET_MS = 24;
/** How long, in ms, the average must stay over budget before the field draws more cheaply. */
export const OVER_BUDGET_FOR_MS = 1000;
/** The newest frame's weight in the average. */
const WEIGHT = 0.1;
/** A gap longer than this, in ms, is a stopped loop or a hidden tab, not a slow frame. */
const MAX_GAP_MS = 250;

export class FrameBudget {
  #average = 1000 / 60;
  #last: number | undefined;
  #overSince: number | undefined;
  #tripped = false;

  /**
   * Records a frame drawn at `now`. True from the frame the average has been over budget long
   * enough.
   */
  frame(now: number): boolean {
    if (this.#tripped) return true;
    const last = this.#last;
    this.#last = now;
    if (last === undefined) return false;
    const gap = now - last;
    if (gap > MAX_GAP_MS) {
      this.#overSince = undefined;
      return false;
    }
    this.#average += (gap - this.#average) * WEIGHT;
    if (this.#average <= FRAME_BUDGET_MS) {
      this.#overSince = undefined;
      return false;
    }
    this.#overSince ??= now;
    this.#tripped = now - this.#overSince >= OVER_BUDGET_FOR_MS;
    return this.#tripped;
  }
}
