import { bisector, greatest, group, least } from "d3";

/** A glucose reading as far as the line's runs go: the server marks the readings that start one. */
export interface RunPoint {
  time: Date;
  startsRun?: boolean;
}

/** A point standing in for the break before the reading that starts a run. */
export type BreakablePoint<T extends RunPoint> = T & { isBreak?: true };

const MS_PER_MINUTE = 60_000;

const byTime = bisector((point: RunPoint) => point.time.getTime());

/**
 * The index of the point that ends the stretch of line drawn over `mills` through `points`, oldest
 * first, or null where none is drawn: before the first point, after the last, and between two
 * runs.
 */
export function drawnSegmentEnd(points: readonly RunPoint[], mills: number): number | null {
  const next = byTime.left(points, mills);
  return next === 0 || next === points.length || points[next].startsRun ? null : next;
}

/**
 * `points`, oldest first, with `startsRun` also set on every reading whose previous one is more
 * than the server's `limitMinutes` (`glucoseGapLimitMinutes`) earlier. It serves the readings that
 * reach the chart without the server's marks: a realtime reading, or the seam of two windows the
 * server judged apart. A mark the server set stays. No limit marks nothing.
 */
export function markGlucoseRuns<T extends RunPoint>(points: T[], limitMinutes: number): T[] {
  if (!(limitMinutes > 0)) return points;
  const limitMs = limitMinutes * MS_PER_MINUTE;
  return points.map((point, i) =>
    i > 0 && !point.startsRun && point.time.getTime() - points[i - 1].time.getTime() > limitMs
      ? { ...point, startsRun: true }
      : point
  );
}

/**
 * `points` with a break in front of each reading that starts a run, for a line or area whose
 * `defined` accessor skips the breaks. A break is a copy of the reading after it, so the accessors
 * that read a point never meet a missing one.
 */
export function withRunBreaks<T extends RunPoint>(points: T[]): BreakablePoint<T>[] {
  return points.flatMap((point, i): BreakablePoint<T>[] =>
    i > 0 && point.startsRun ? [{ ...point, isBreak: true }, point] : [point]
  );
}

/** How a chart draws a reading's dot. */
export interface DotScale {
  /** The time one pixel of the x axis covers, or 0 while the plot has no width. */
  msPerPixel: number;
  /** The dot's radius in pixels. */
  radius: number;
}

/** The dots of `radius` pixels on an x axis from `from` to `to` that is `width` pixels wide. */
export function dotScale(
  from: Date | number,
  to: Date | number,
  width: number,
  radius: number
): DotScale {
  return { msPerPixel: width > 0 ? (Number(to) - Number(from)) / width : 0, radius };
}

/**
 * The readings to show as dots because the line of their run is shorter than a dot is wide: every
 * reading of the run, so a low one does not hide behind the one after it. Of readings at one time
 * only the last is kept, and of those within one pixel only the lowest and the highest, so there
 * are never more than two dots for each pixel. Without a width, only a run at a single time has
 * dots.
 */
export function loneRunPoints<T extends RunPoint>(
  points: T[],
  valueOf: (point: T) => number,
  { msPerPixel, radius }: DotScale
): T[] {
  const dotMs = 2 * radius * msPerPixel;
  const dots: T[] = [];
  let start = 0;
  for (let end = 1; end <= points.length; end++) {
    if (end < points.length && !points[end].startsRun) continue;
    const span = points[end - 1].time.getTime() - points[start].time.getTime();
    if (span === 0 || span < dotMs) {
      for (let i = start; i < end; i++) {
        const resent = i + 1 < end && points[i + 1].time.getTime() === points[i].time.getTime();
        if (!resent) dots.push(points[i]);
      }
    }
    start = end;
  }
  return msPerPixel > 0 ? extremesPerPixel(dots, valueOf, msPerPixel) : dots;
}

function extremesPerPixel<T extends RunPoint>(
  dots: T[],
  valueOf: (point: T) => number,
  msPerPixel: number
): T[] {
  // Whole milliseconds, so rounding in the domain of a pan does not move the pixels' edges.
  const pixelMs = Math.max(1, Math.round(msPerPixel));
  const pixels = group(dots, (dot) => Math.floor(dot.time.getTime() / pixelMs));
  // d3 takes a function without exactly one parameter for a comparator.
  const value = (dot: T) => valueOf(dot);
  return [...pixels.values()].flatMap((pixel) => {
    const lowest = least(pixel, value);
    const highest = greatest(pixel, value);
    return pixel.filter((dot) => dot === lowest || dot === highest);
  });
}

/** Whether `count` readings leave room for a point each across `width` pixels. */
export const pointsFit = (count: number, width: number): boolean =>
  count / Math.max(width, 1) < 0.5;

/** The `defined` accessor of a line or area drawn over `withRunBreaks`. */
export const isDrawn = (point: { isBreak?: true }): boolean => point.isBreak !== true;
