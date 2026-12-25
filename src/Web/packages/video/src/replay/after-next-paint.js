/**
 * The app's `afterNextPaint` without the frame: a render runs `requestAnimationFrame` only when it
 * seeks, so a page that draws a part per frame would hold just its first part while a film sets
 * up.
 */
export function afterNextPaint(callback) {
  const timeout = setTimeout(callback, 0);
  return () => clearTimeout(timeout);
}
