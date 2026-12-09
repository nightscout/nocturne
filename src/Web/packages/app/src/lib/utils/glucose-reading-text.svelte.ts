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
   * no current reading.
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

/**
 * The text every surface of the live reading shows and speaks, so they agree.
 * The range is the server's status, never derived from the value. A reading
 * that is not current (none, stale or disconnected) has neither.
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
  if (!current || glucose.value === null)
    return { rangeLabel: undefined, announcement: "" };
  const rangeLabel =
    glucose.status === undefined ? undefined : rangeLabels()[glucose.status];
  const parts = [
    `${formatGlucoseValue(glucose.value, units)} ${getUnitLabel(units)}`,
    `trend ${getDirectionInfo(glucose.direction).label}`,
    ...(rangeLabel === undefined ? [] : [rangeLabel]),
  ];
  return { rangeLabel, announcement: parts.join(", ") };
}
