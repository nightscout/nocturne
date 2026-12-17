import { glucoseAxisMax, highestGlucose } from "@nocturne/charts/core";

/**
 * The one glucose ceiling every day of a view draws against, calendar cells, picker cells and day
 * tiles alike.
 */
export function daysGlucoseCeiling(
  days: Iterable<{ entries?: ReadonlyArray<{ mgdl?: number | null }> | null }>
): number | null {
  function* readings() {
    for (const day of days) {
      if (!day.entries) continue;
      for (const entry of day.entries) yield entry.mgdl;
    }
  }
  return glucoseAxisMax(highestGlucose(readings()));
}
