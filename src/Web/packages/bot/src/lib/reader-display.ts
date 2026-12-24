import { GlucoseUnit } from "@nocturne/api-client";
import { toDate } from "@nocturne/ui/relative-time";

export type GlucoseUnitLabel = "mg/dL" | "mmol/L";

/** How a message writes glucose and times for the person who reads it. */
export interface ReaderDisplay {
  unit: GlucoseUnitLabel;
  /** An IANA id; undefined writes times in UTC. */
  timeZone?: string;
}

/** For a reader the API said nothing of. */
export const UNKNOWN_DISPLAY: ReaderDisplay = { unit: "mg/dL" };

export function readerDisplay(sent: { glucoseUnits?: string; timeZone?: string }): ReaderDisplay {
  return {
    unit: sent.glucoseUnits === GlucoseUnit.Mmol ? "mmol/L" : "mg/dL",
    timeZone: sent.timeZone,
  };
}

const clockFormat = (locale: string, timeZone: string) =>
  new Intl.DateTimeFormat(locale, {
    hour: "numeric",
    minute: "2-digit",
    timeZone,
    timeZoneName: "short",
  });

/**
 * The time of day in the site's zone with the zone's short name, or its offset where the locale has
 * none ("10:05 PM EST", "5:05 AM GMT+2"): the reader may be in another zone. A zone this runtime
 * does not know reads as UTC, so the alert still goes out. Null when `at` is not a date.
 */
export function clockTime(
  at: string | undefined,
  timeZone: string | undefined,
  locale: string = new Intl.DateTimeFormat().resolvedOptions().locale
): string | null {
  const date = toDate(at);
  if (!date) return null;
  try {
    return clockFormat(locale, timeZone ?? "UTC").format(date);
  } catch {
    return clockFormat(locale, "UTC").format(date);
  }
}
