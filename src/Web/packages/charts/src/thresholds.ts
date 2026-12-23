/**
 * The single set of glucose cut-points used for display bucketing.
 *
 * Prefer the tenant's own thresholds: the backend owns them and ships them with the data
 * (`ChartData.thresholds`, `Actogram.thresholds`). Pass those through `resolveChartThresholds` so a
 * partial payload falls back here. `FALLBACK_GLUCOSE_THRESHOLDS` is for surfaces that have no
 * access to them at all, and is the only hardcoded set in the app.
 */

import type { ChartThresholdsDto } from "./dto.js";
import type { GlucoseThresholds } from "./colors.js";

export type { GlucoseThresholds };

/** `ChartThresholdsDto` with the cut-points resolved. A target is null when there is no profile. */
export type ChartThresholds = Required<Omit<ChartThresholdsDto, "targetLow" | "targetHigh">> & {
  targetLow: number | null;
  targetHigh: number | null;
};

/**
 * Cut-points in mg/dL used when the tenant's own are unavailable. These are the boundaries the
 * time-in-range reports use: 70-180 in range, 54 the urgent-low cut, 250 the very-high cut.
 */
export const FALLBACK_GLUCOSE_THRESHOLDS: GlucoseThresholds = {
  veryLow: 54,
  low: 70,
  high: 180,
  veryHigh: 250,
};

/**
 * Overlay backend-supplied chart thresholds on the fallbacks. A supplied 0 cut-point is treated as
 * absent: the API sends 0 for a tenant with no profile yet and an all-zero DTO to a caller without
 * glucose read, and 0 would collapse the buckets onto each other. The targets are the backend's
 * call, so any value it sends is kept.
 *
 * Null is not an absent cut-point: it says the person's thresholds are not known (their read is out
 * or failed), and stays null. A chart then draws no range and no range colour, since the fallbacks
 * would read as the person's own.
 */
export function resolveChartThresholds(
  supplied?: ChartThresholdsDto | Partial<ChartThresholds>
): ChartThresholds;
export function resolveChartThresholds(
  supplied: ChartThresholdsDto | Partial<ChartThresholds> | null | undefined
): ChartThresholds | null;
export function resolveChartThresholds(
  supplied?: ChartThresholdsDto | Partial<ChartThresholds> | null
): ChartThresholds | null {
  if (supplied === null) return null;
  return {
    veryLow: supplied?.veryLow || FALLBACK_GLUCOSE_THRESHOLDS.veryLow,
    low: supplied?.low || FALLBACK_GLUCOSE_THRESHOLDS.low,
    high: supplied?.high || FALLBACK_GLUCOSE_THRESHOLDS.high,
    veryHigh: supplied?.veryHigh || FALLBACK_GLUCOSE_THRESHOLDS.veryHigh,
    targetLow: supplied?.targetLow ?? null,
    targetHigh: supplied?.targetHigh ?? null,
  };
}

/** The share of headroom above the highest reading a glucose axis keeps. */
export const GLUCOSE_AXIS_HEADROOM = 1.05;

/**
 * The upper end of a glucose axis in mg/dL: the higher of `highest` and `veryHigh`, with headroom,
 * so no reading is clipped and a trace is never drawn flatter than the very-high cut. Null when
 * there are no readings (`highest` is null or not above 0). `veryHigh` is a person's own
 * urgent-high cut where the surface has one.
 */
export function glucoseAxisMax(
  highest: number | null | undefined,
  veryHigh: number = FALLBACK_GLUCOSE_THRESHOLDS.veryHigh
): number | null {
  if (highest == null || highest <= 0) return null;
  return Math.max(veryHigh, highest) * GLUCOSE_AXIS_HEADROOM;
}

/**
 * {@link glucoseAxisMax} for a chart that keeps its axis without readings, because it draws other
 * things on the same plot or says in it why it is empty: the axis then ends at the padded very-high
 * cut.
 */
export function glucoseAxisMaxOrFloor(highest: number | null): number {
  return glucoseAxisMax(highest) ?? FALLBACK_GLUCOSE_THRESHOLDS.veryHigh * GLUCOSE_AXIS_HEADROOM;
}

/** The highest of `values` in mg/dL, or null when there are none. */
export function highestGlucose(values: Iterable<number | null | undefined>): number | null {
  const present = [...values].filter((value): value is number => value != null);
  return present.length > 0 ? present.reduce((a, b) => Math.max(a, b)) : null;
}
