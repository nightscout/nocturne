import type { TenantOverviewPoint, TenantOverviewThresholds } from "@nocturne/api-client";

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

export function traceThresholds(thresholds: TenantOverviewThresholds | undefined) {
  return {
    veryLow: thresholds?.urgentLow,
    low: thresholds?.low,
    high: thresholds?.high,
    veryHigh: thresholds?.urgentHigh,
  };
}
