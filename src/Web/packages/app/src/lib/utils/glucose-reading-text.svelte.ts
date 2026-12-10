import { GlucoseStatus } from "@nocturne/api-client";
import {
  formatGlucoseValue,
  getUnitLabel,
  type GlucoseUnits,
} from "@nocturne/ui/glucose";
import { getDirectionInfo } from "./direction-info.svelte.js";

export interface GlucoseReadingText {
  /**
   * The range as text, from the server's status. Undefined when the status
   * names no range.
   */
  rangeLabel: string | undefined;
  /**
   * What a screen reader speaks when the reading changes. Empty when there is
   * no current reading or the server has not classified it.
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

function announcementOf(
  reading: string,
  direction: string,
  range: string | undefined
): string {
  if (range === undefined) {
    // @wc-include
    return `${reading}, trend ${direction}`;
  }
  // @wc-include
  return `${reading}, trend ${direction}, ${range}`;
}

/**
 * The text every surface of the live reading shows and speaks, so they agree.
 * The range is the server's status, never derived from the value. A reading
 * that is not current (none, stale or disconnected) has neither. A reading is
 * spoken only once the server has classified it, so it is spoken once, with its
 * range; a failed summary refresh leaves it unspoken until the next reading.
 *
 * @param glucose The reading: its value in mg/dL, its direction in either
 *   spelling, its status.
 * @param units The units the surface shows the value in.
 */
export function glucoseReadingText(
  glucose: {
    readonly value: number | null;
    readonly direction: string;
    readonly status: GlucoseStatus | undefined;
  },
  units: GlucoseUnits,
  current: boolean
): GlucoseReadingText {
  if (!current || glucose.value === null || glucose.status === undefined)
    return { rangeLabel: undefined, announcement: "" };
  const rangeLabel = rangeLabels()[glucose.status];
  return {
    rangeLabel,
    announcement: announcementOf(
      `${formatGlucoseValue(glucose.value, units)} ${getUnitLabel(units)}`,
      getDirectionInfo(glucose.direction).label,
      rangeLabel
    ),
  };
}
