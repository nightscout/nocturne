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

/**
 * "New York time" for "America/New_York". An id that names no place reads as its short name or
 * offset, because the sign in an id such as "Etc/GMT-2" is the reverse of the offset people know.
 */
function zoneText(date: Date, timeZone: string, locale: string): string {
  if (timeZone.includes("/") && !timeZone.startsWith("Etc/")) {
    return `${timeZone.slice(timeZone.lastIndexOf("/") + 1).replaceAll("_", " ")} time`;
  }
  const parts = new Intl.DateTimeFormat(locale, { timeZone, timeZoneName: "short" });
  return parts.formatToParts(date).find((p) => p.type === "timeZoneName")?.value ?? timeZone;
}

function zonedTime(date: Date, timeZone: string, locale: string): string {
  const time = new Intl.DateTimeFormat(locale, { hour: "numeric", minute: "2-digit", timeZone });
  return `${time.format(date)}, ${zoneText(date, timeZone, locale)}`;
}

/**
 * The time of day in the site's zone, with the zone named because the reader may be in another:
 * "10:05 PM, New York time". A zone this runtime does not know reads as UTC, so the alert still
 * goes out. Null when `at` is not a date.
 */
export function clockTime(
  at: string | undefined,
  timeZone: string | undefined,
  locale: string = new Intl.DateTimeFormat().resolvedOptions().locale
): string | null {
  const date = toDate(at);
  if (!date) return null;
  try {
    return zonedTime(date, timeZone ?? "UTC", locale);
  } catch {
    return zonedTime(date, "UTC", locale);
  }
}
