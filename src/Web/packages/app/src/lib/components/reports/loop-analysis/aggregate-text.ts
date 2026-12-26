import type { LoopAnalysisAggregate } from "#lib/api/index.js";
import { estimated, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";

type PercentileKey = "p10" | "p25" | "p50" | "p75" | "p90";

/**
 * A percentile of a spread as text: LOW or HIGH, with no unit, when it is a stand-in, and marked
 * when it is a change taken from one.
 */
export function percentileText(
  spread: LoopAnalysisAggregate,
  key: PercentileKey,
  format: (value: number) => string
): string {
  const side = spread.outsideSensorRange?.[key];
  return side
    ? shownGlucose(0, side)
    : estimated(format(spread[key] ?? 0), spread.percentilesAreEstimates);
}

/** The mean of a spread as text, marked when it counts a stand-in. */
export const meanText = (
  spread: LoopAnalysisAggregate,
  format: (value: number) => string
): string => estimated(format(spread.mean ?? 0), spread.meanIsEstimate);
