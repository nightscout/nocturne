import type {
  TenantOverviewPoint,
  TenantOverviewThresholds,
} from "@nocturne/api-client";

const Y_HEADROOM = 1.05;

export interface TracePoint {
  mills: number;
  mgdl: number;
}

export function tracePoints(points: TenantOverviewPoint[] | undefined): TracePoint[] {
  return (points ?? []).flatMap((point) =>
    point.timestamp && point.mgdl != null
      ? [{ mills: new Date(point.timestamp).getTime(), mgdl: point.mgdl }]
      : []
  );
}

/**
 * The ceiling of a trace: the highest of the urgent-high cut and the highest
 * reading, with headroom, so no reading is clipped. Null when there are no
 * readings.
 */
export function traceYMax(
  urgentHigh: number | undefined,
  points: TracePoint[]
): number | null {
  if (points.length === 0) return null;
  const highest = Math.max(
    urgentHigh ?? 0,
    ...points.map((point) => point.mgdl)
  );
  return highest > 0 ? highest * Y_HEADROOM : null;
}

export function traceThresholds(
  thresholds: TenantOverviewThresholds | undefined,
  points: TracePoint[]
) {
  return {
    veryLow: thresholds?.urgentLow,
    low: thresholds?.low,
    high: thresholds?.high,
    veryHigh: thresholds?.urgentHigh,
    glucoseYMax: traceYMax(thresholds?.urgentHigh, points) ?? undefined,
  };
}
