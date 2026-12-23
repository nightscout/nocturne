import type { TenantOverviewPoint, TenantOverviewThresholds } from "@nocturne/api-client";
import type { SparklineEntry } from "#lib/components/calendar/sparkline-entry.js";

export function tracePoints(points: TenantOverviewPoint[] | undefined): SparklineEntry[] {
  return (points ?? []).flatMap((point) =>
    point.timestamp && point.mgdl != null
      ? [
          {
            mills: new Date(point.timestamp).getTime(),
            mgdl: point.mgdl,
            startsRun: point.startsRun,
          },
        ]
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
