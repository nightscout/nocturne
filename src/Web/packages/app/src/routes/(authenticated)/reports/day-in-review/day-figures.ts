import type { BasicGlucoseStats } from "@nocturne/api-client";
import { bgEdges, bgLabel, bgText, onePlacePercent } from "#lib/utils/formatting.js";
import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";

const NO_FIGURE = "–";

/**
 * The API sends 0 for every figure of a day with no readings, so a count of 0 means none of them
 * exist.
 */
function hasReadings(stats: BasicGlucoseStats | undefined): boolean {
  return (stats?.count ?? 0) > 0;
}

export function glucoseFigure(
  stats: BasicGlucoseStats | undefined,
  figure: "mean" | "median" | "standardDeviation"
): string {
  const mgdl = stats?.[figure];
  const side = figure === "median" ? stats?.percentiles?.outsideSensorRange?.p50 : undefined;
  if (hasReadings(stats) && mgdl != null && side) return shownGlucose(mgdl, side);
  return hasReadings(stats) && mgdl != null ? `${bgText(mgdl)} ${bgLabel()}` : NO_FIGURE;
}

export function glucoseSpan(stats: BasicGlucoseStats | undefined): string {
  if (!hasReadings(stats) || stats?.min == null || stats.max == null) return NO_FIGURE;
  if (!stats.minOutsideSensorRange && !stats.maxOutsideSensorRange)
    return `${bgEdges(stats.min, stats.max)} ${bgLabel()}`;
  const lowest = shownGlucose(stats.min, stats.minOutsideSensorRange);
  const highest = shownGlucose(stats.max, stats.maxOutsideSensorRange);
  // LOW and HIGH take no unit, so it stands only beside a number.
  return stats.minOutsideSensorRange && stats.maxOutsideSensorRange
    ? `${lowest}–${highest}`
    : `${lowest}–${highest} ${bgLabel()}`;
}

export function percentText(value: number | null | undefined): string {
  return value == null ? NO_FIGURE : onePlacePercent(value);
}
