import { drawnSegmentEnd, loneRunPoints, type RunPoint } from "@nocturne/charts/core";
import type { GlucoseTracePoint } from "#lib/api/index.js";

/** The radius, in pixels, of the dot drawn for a point that is a run of its own. */
export const DOT_RADIUS = 2;

export interface TracePoint extends RunPoint {
  t: number;
  /** The average of the bucket. */
  v: number;
  low: number;
  high: number;
}

export function tracePoints(trace: GlucoseTracePoint[] | null): TracePoint[] {
  return (trace ?? []).map((p) => ({
    t: p.mills ?? 0,
    time: new Date(p.mills ?? 0),
    v: p.average ?? 0,
    low: p.min ?? 0,
    high: p.max ?? 0,
    startsRun: p.startsRun,
  }));
}

/**
 * The point to read at `mills`, or null where nothing is drawn: the nearer end of the line segment
 * drawn there, else a point drawn as a dot no more than `dotReachMs` away.
 */
export function drawnPointAt<T extends RunPoint>(
  points: T[],
  mills: number,
  dotReachMs: number
): T | null {
  const distance = (point: T) => Math.abs(point.time.getTime() - mills);
  const end = drawnSegmentEnd(points, mills);
  if (end !== null) {
    const [before, after] = [points[end - 1], points[end]];
    return distance(before) < distance(after) ? before : after;
  }
  return loneRunPoints(points).find((point) => distance(point) <= dotReachMs) ?? null;
}
