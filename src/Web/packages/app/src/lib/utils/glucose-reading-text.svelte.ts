import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { getUnitLabel, shownDirection, type GlucoseUnits } from "@nocturne/ui/glucose";
import { bgText } from "#lib/utils/formatting.js";
import { getDirectionInfo } from "./direction-info.svelte.js";

export interface GlucoseReadingText {
  /**
   * What a screen reader speaks when the reading changes. Empty when there is no current reading or
   * the server has not classified it.
   */
  announcement: string;
}

/** Built per call so wuchale reads them in the current locale. */
function rangeLabels(): Partial<Record<GlucoseStatus, string>> {
  return {
    // @wc-include
    [GlucoseStatus.UrgentLow]: "Very low",
    // @wc-include
    [GlucoseStatus.Low]: "Low",
    // @wc-include
    [GlucoseStatus.InRange]: "In range",
    // @wc-include
    [GlucoseStatus.High]: "High",
    // @wc-include
    [GlucoseStatus.UrgentHigh]: "Very high",
  };
}

/** The word for a server status that names a range. */
export const rangeWord = (status: GlucoseStatus | undefined): string | undefined =>
  status && rangeLabels()[status];

/** The value as it is spoken: "HIGH" alone would read as the range that follows it. */
export function spokenValue(
  mgdl: number,
  side: SensorRangeSide | undefined,
  units: GlucoseUnits
): string {
  // @wc-include
  if (side === SensorRangeSide.Below) return "Below the range of the sensor";
  // @wc-include
  if (side === SensorRangeSide.Above) return "Above the range of the sensor";
  return `${bgText(mgdl, units)} ${getUnitLabel(units)}`;
}

function announcementOf(
  reading: string,
  direction: string | null,
  range: string | undefined
): string {
  if (direction === null) return range === undefined ? reading : `${reading}, ${range}`;
  if (range === undefined) {
    // @wc-include
    return `${reading}, trend ${direction}`;
  }
  // @wc-include
  return `${reading}, trend ${direction}, ${range}`;
}

/**
 * What every surface of the live reading speaks, so they agree. The range is the server's status,
 * never derived from the value. A reading that is not current (none, stale or disconnected) is not
 * spoken. A reading is spoken only once the server has classified it, so it is spoken once, with
 * its range; a failed summary refresh leaves it unspoken until the next reading.
 *
 * @param glucose The reading: its value in mg/dL, the side of the sensor's range it was past, its
 *   direction in either spelling, its status.
 * @param units The units the surface shows the value in.
 * @param current Whether the reading is current and the page has read it itself. A live region that
 *   arrives with its text already in it is not spoken, so the reading a document came with is left
 *   out until then.
 */
export function glucoseReadingText(
  glucose: {
    readonly value: number | null;
    readonly outsideSensorRange?: SensorRangeSide;
    readonly direction: string;
    readonly status: GlucoseStatus | undefined;
  },
  units: GlucoseUnits,
  current: boolean
): GlucoseReadingText {
  if (!current || glucose.value === null || glucose.status === undefined)
    return { announcement: "" };
  const direction = shownDirection(glucose.direction, glucose.outsideSensorRange);
  return {
    announcement: announcementOf(
      spokenValue(glucose.value, glucose.outsideSensorRange, units),
      direction === null ? null : getDirectionInfo(direction).label,
      rangeWord(glucose.status)
    ),
  };
}
