import { bisector, curveMonotoneX, path } from "d3";
import type { RunPoint } from "./glucose-runs.js";

type LinePoint = RunPoint & { sgv: number };

const byTime = bisector((point: LinePoint) => point.time.getTime());

/**
 * The height in mg/dL at `mills` of the line drawn through `points`, oldest first, or null where
 * none is drawn: before the first point, after the last, and between two runs. Read off
 * `curveMonotoneX`, which the tracks draw with, because the curve can stand far above the straight
 * line between two readings. It never leaves their range.
 */
export function lineHeightAt(points: readonly LinePoint[], mills: number): number | null {
  const next = byTime.left(points, mills);
  if (next === 0 || next === points.length || points[next].startsRun) return null;

  const from = points[next - 1];
  const to = points[next];
  const before = next > 1 && !from.startsRun ? [points[next - 2]] : [];
  const after = next + 1 < points.length && !points[next + 1].startsRun ? [points[next + 1]] : [];

  const end = to.time.getTime();
  const third = (to.sgv - from.sgv) / 3;
  // The curve's two control heights. A run of two points is a straight line, which has none.
  let controls = [from.sgv + third, to.sgv - third];
  const pen = path();
  pen.bezierCurveTo = (_x1, y1, _x2, y2, x, y) => {
    if (x === end && y === to.sgv) controls = [y1, y2];
  };
  const curve = curveMonotoneX(pen);
  curve.lineStart();
  for (const point of [...before, from, to, ...after]) curve.point(point.time.getTime(), point.sgv);
  curve.lineEnd();

  const along = (mills - from.time.getTime()) / (end - from.time.getTime());
  const left = 1 - along;
  return (
    left ** 3 * from.sgv +
    3 * left ** 2 * along * controls[0] +
    3 * left * along ** 2 * controls[1] +
    along ** 3 * to.sgv
  );
}
