import { drawnSegmentEnd, loneRunPoints, type RunPoint } from "@nocturne/charts/core";
import type { GlucoseTracePoint, SensorRangeSide } from "#lib/api/index.js";

/** The radius, in pixels, of the dot drawn for a run too short for a line. */
export const DOT_RADIUS = 2;

export interface TracePoint extends RunPoint {
  t: number;
  /** The average of the bucket. */
  v: number;
  low: number;
  high: number;
  side?: SensorRangeSide;
  isEstimate?: boolean;
}

export function tracePoints(trace: GlucoseTracePoint[] | null): TracePoint[] {
  return (trace ?? []).map((p) => ({
    t: p.mills ?? 0,
    time: new Date(p.mills ?? 0),
    v: p.average ?? 0,
    low: p.min ?? 0,
    high: p.max ?? 0,
    startsRun: p.startsRun,
    side: p.outsideSensorRange,
    isEstimate: p.isEstimate,
  }));
}

/**
 * The point to read at `mills`, or null where nothing is drawn: the nearer end of the line segment
 * drawn there, else the nearest point drawn as a dot, no more than `dotReachMs` away.
 */
export function drawnPointAt<T extends RunPoint>(
  points: T[],
  mills: number,
  dotReachMs: number
): T | null {
  const end = drawnSegmentEnd(points, mills);
  if (end !== null) {
    const [before, after] = [points[end - 1], points[end]];
    return distance(before, mills) < distance(after, mills) ? before : after;
  }
  return nearestDot(points, mills, dotReachMs);
}

const distance = (point: RunPoint, mills: number) => Math.abs(point.time.getTime() - mills);

/** The nearest of `points` drawn as a dot, no more than `reachMs` from `mills`. */
export function nearestDot<T extends RunPoint>(
  points: T[],
  mills: number,
  reachMs: number
): T | null {
  let nearest: T | null = null;
  for (const point of loneRunPoints(points)) {
    if (nearest === null || distance(point, mills) < distance(nearest, mills)) nearest = point;
  }
  return nearest !== null && distance(nearest, mills) <= reachMs ? nearest : null;
}
