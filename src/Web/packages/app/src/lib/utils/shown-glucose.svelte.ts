import { SensorRangeSide } from "@nocturne/api-client";
import type { GlucoseUnits } from "@nocturne/ui/glucose";
import { bgLabel, bgText } from "#lib/utils/formatting.js";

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

/** {@link shownGlucose} with the unit after a number, in the units the person reads. */
export const shownGlucoseWithUnit = (
  mgdl: number,
  side: SensorRangeSide | null | undefined
): string => (side ? shownGlucose(mgdl, side) : `${bgText(mgdl)} ${bgLabel()}`);

/** A forecast value as text, marked when the forecast starts from a reading past the sensor's range. */
export const estimated = (text: string, isEstimate: boolean | undefined): string =>
  isEstimate ? `≈${text}` : text;
