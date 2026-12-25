import { bisector } from "d3";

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

/**
 * The reading to show as a dot for each run a line and an area leave undrawn: the last reading of a
 * run that spans less than a minute, such as one reading alone or one sent twice.
 */
export function loneRunPoints<T extends RunPoint>(points: T[]): T[] {
  let start = 0;
  return points.filter((point, i) => {
    if (point.startsRun) start = i;
    const endsRun = i === points.length - 1 || points[i + 1].startsRun === true;
    return endsRun && point.time.getTime() - points[start].time.getTime() < MS_PER_MINUTE;
  });
}

/** Whether `count` readings leave room for a point each across `width` pixels. */
export const pointsFit = (count: number, width: number): boolean =>
  count / Math.max(width, 1) < 0.5;

/**
 * What a glucose line draws of `points`, oldest first: the `line`, for the `isDrawn` accessor, and
 * the readings shown as `dots`, which are all of them with `showPoints` and else the runs too short
 * for a line.
 */
export function glucoseMarks<T extends RunPoint>(
  points: T[],
  showPoints: boolean
): { line: BreakablePoint<T>[]; dots: T[] } {
  return { line: withRunBreaks(points), dots: showPoints ? points : loneRunPoints(points) };
}

/** The `defined` accessor of a line or area drawn over `withRunBreaks`. */
export const isDrawn = (point: { isBreak?: true }): boolean => point.isBreak !== true;
