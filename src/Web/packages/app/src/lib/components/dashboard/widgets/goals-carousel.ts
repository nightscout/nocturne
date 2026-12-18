/** How far a touch must travel sideways, in CSS pixels, before it counts as a swipe. */
export const SWIPE_DISTANCE = 40;

/** The index `by` places from `index` in a list of `count`, round from the last to the first. */
export function step(index: number, by: number, count: number): number {
  if (count <= 0) return 0;
  return (((index + by) % count) + count) % count;
}

/**
 * The move a sideways swipe of `dx` pixels asks for: a swipe to the left shows the next item (1),
 * to the right the previous one (-1), and a shorter one none (0).
 */
export function swipeStep(dx: number): -1 | 0 | 1 {
  if (Math.abs(dx) < SWIPE_DISTANCE) return 0;
  return dx < 0 ? 1 : -1;
}
