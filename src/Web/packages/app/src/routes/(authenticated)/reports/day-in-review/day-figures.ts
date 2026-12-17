import type { BasicGlucoseStats } from "@nocturne/api-client";
import { bgEdges, bgLabel, bgText, onePlacePercent } from "#lib/utils/formatting.js";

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
  return hasReadings(stats) && mgdl != null ? `${bgText(mgdl)} ${bgLabel()}` : NO_FIGURE;
}

export function glucoseSpan(stats: BasicGlucoseStats | undefined): string {
  return hasReadings(stats) && stats?.min != null && stats.max != null
    ? `${bgEdges(stats.min, stats.max)} ${bgLabel()}`
    : NO_FIGURE;
}

export function percentFigure(value: number | null | undefined): string {
  return value == null ? NO_FIGURE : onePlacePercent(value);
}
