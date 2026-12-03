/**
 * The most one frame moves a slide's clock, in seconds. Browsers run no frames in a hidden tab,
 * so the first frame back would otherwise carry the whole time away and end the slide.
 */
export const MAX_FRAME_SECONDS = 0.1;

/** The seconds a slide's clock moves between two frames' timestamps, in ms. */
export function frameSeconds(before: number, now: number): number {
  return Math.min(MAX_FRAME_SECONDS, Math.max(0, (now - before) / 1000));
}

/** A slide's progress, 0 to 1, after one frame of `seconds` on a slide that lasts `slideSeconds`. */
export function advance(progress: number, seconds: number, slideSeconds: number): number {
  return Math.min(1, progress + seconds / Math.max(0.001, slideSeconds));
}
