import { SensorRangeSide } from "@nocturne/api-client";
import { shownDirection, type GlucoseUnits } from "@nocturne/ui/glucose";
import { bgLabel, bgText } from "#lib/utils/formatting.js";

/**
 * The value of a reading in mg/dL, or null when it has none: a legacy `sgv` entry without a value
 * is stored as 0, which no sensor measures.
 */
export const measuredMgdl = (mgdl: number | null | undefined): number | null =>
  mgdl != null && mgdl > 0 ? mgdl : null;

/**
 * The side of the sensor's range a reading says it was past. An entry holds it as the text it was
 * uploaded with, in any case; text that names no side says nothing.
 */
export function rangeSideOf(text: string | null | undefined): SensorRangeSide | undefined {
  const name = text?.toLowerCase();
  return Object.values(SensorRangeSide).find((side) => side.toLowerCase() === name);
}

/**
 * The text of a reading's value: LOW or HIGH, as the CGM shows it, when glucose was past what the
 * sensor can measure, and else the number in `units`. The number stored with such a reading is a
 * stand-in, so it is not shown, and the word takes no unit.
 */
export function shownGlucose(
  mgdl: number,
  side: SensorRangeSide | null | undefined,
  units?: GlucoseUnits
): string {
  // @wc-include
  if (side === SensorRangeSide.Below) return "LOW";
  // @wc-include
  if (side === SensorRangeSide.Above) return "HIGH";
  return bgText(mgdl, units);
}

/** The direction and the change a surface shows beside a reading; either can be missing. */
export interface ShownTrend {
  direction: string | null;
  change: number | null;
}

/**
 * The trend to show beside a reading, or null for none: without a value there is nothing to
 * describe, and the trend of an old reading describes glucose that is no longer current.
 */
export function shownTrend(
  glucose: {
    readonly value: number | null;
    readonly direction: string;
    readonly outsideSensorRange?: SensorRangeSide;
    readonly bgDelta: number | null;
  },
  stale: boolean
): ShownTrend | null {
  if (glucose.value === null || stale) return null;
  return {
    direction: shownDirection(glucose.direction, glucose.outsideSensorRange),
    change: glucose.bgDelta,
  };
}

/**
 * The glucose a loop dosed from, with its unit: for a reading past the range of the sensor, the
 * word and the number the loop used in its place, since the number explains the dose but was not
 * measured.
 */
export function loopGlucoseText(
  mgdl: number,
  side: SensorRangeSide | null | undefined,
  units?: GlucoseUnits
): string {
  const used = `${bgText(mgdl, units)} ${bgLabel(units)}`;
  // @wc-include
  return side ? `${shownGlucose(mgdl, side)}, loop used ${used}` : used;
}

/** {@link shownGlucose} with the unit after a number, in the units the person reads. */
export const shownGlucoseWithUnit = (
  mgdl: number,
  side: SensorRangeSide | null | undefined
): string => (side ? shownGlucose(mgdl, side) : `${bgText(mgdl)} ${bgLabel()}`);

/** A forecast or a change as text, marked when it is taken from a reading past the sensor's range. */
export const estimated = (text: string, isEstimate: boolean | undefined): string =>
  isEstimate ? `≈${text}` : text;
