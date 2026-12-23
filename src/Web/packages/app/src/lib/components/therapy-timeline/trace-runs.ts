import { least } from "d3";
import { drawnSegmentEnd, type RunPoint } from "@nocturne/charts/core";
import type { GlucoseTracePoint } from "#lib/api/index.js";

/** The radius, in pixels, of a dot in a run too short for a line. */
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
 * The point to read at `mills`, or null where nothing is drawn: the nearest of `dots`, the points
 * drawn as one, no more than `dotReachMs` away, else the nearer end of the line segment drawn
 * there. The dots go first, so a run drawn as dots never reads a point that has none.
 */
export function drawnPointAt<T extends RunPoint>(
  points: T[],
  dots: T[],
  mills: number,
  dotReachMs: number
): T | null {
  const distance = (point: T) => Math.abs(point.time.getTime() - mills);
  const nearest = least(dots, distance);
  if (nearest !== undefined && distance(nearest) <= dotReachMs) return nearest;
  const end = drawnSegmentEnd(points, mills);
  if (end === null) return null;
  const [before, after] = [points[end - 1], points[end]];
  return distance(before) < distance(after) ? before : after;
}
