import { GlucoseUnit, TimeFormatPreference } from "@nocturne/api-client";
import { toDate } from "@nocturne/ui/relative-time";

export type GlucoseUnitLabel = "mg/dL" | "mmol/L";

/** How a message writes times for the person who reads it. */
export interface ReaderClock {
  /** An IANA id; undefined writes times in UTC. */
  timeZone?: string;
  /** Undefined writes times in the format of the server's locale. */
  hourCycle?: "h12" | "h23";
}

/** How a message writes glucose and times for the person who reads it. */
export interface ReaderDisplay extends ReaderClock {
  unit: GlucoseUnitLabel;
}

/** For a reader the API said nothing of. */
export const UNKNOWN_DISPLAY: ReaderDisplay = { unit: "mg/dL" };

function hourCycleOf(timeFormat: string | undefined): ReaderClock["hourCycle"] {
  switch (timeFormat) {
    case TimeFormatPreference.TwelveHour:
      return "h12";
    case TimeFormatPreference.TwentyFourHour:
      return "h23";
    default:
      return undefined;
  }
}

export function readerClock(sent: { timeZone?: string; timeFormat?: string }): ReaderClock {
  return { timeZone: sent.timeZone, hourCycle: hourCycleOf(sent.timeFormat) };
}

export function readerDisplay(sent: {
  glucoseUnits?: string;
  timeZone?: string;
  timeFormat?: string;
}): ReaderDisplay {
  return {
    unit: sent.glucoseUnits === GlucoseUnit.Mmol ? "mmol/L" : "mg/dL",
    ...readerClock(sent),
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

function onSameDay(a: Date, b: Date, timeZone: string): boolean {
  const day = new Intl.DateTimeFormat("en", { dateStyle: "short", timeZone });
  return day.format(a) === day.format(b);
}

function zonedTime(
  date: Date,
  sentAt: Date,
  timeZone: string,
  hourCycle: ReaderClock["hourCycle"],
  locale: string
): string {
  const time = new Intl.DateTimeFormat(locale, {
    ...(onSameDay(date, sentAt, timeZone) ? {} : { month: "short", day: "numeric" }),
    hour: "numeric",
    minute: "2-digit",
    hourCycle,
    timeZone,
  });
  return `${time.format(date)}, ${zoneText(date, timeZone, locale)}`;
}

/**
 * The time of day in the site's zone, with the zone named because the reader may be in another:
 * "10:05 PM, New York time". The date stands before it only when that is another day in the zone
 * than `sentAt`, when the message goes out. A zone this runtime does not know reads as UTC, so the
 * alert still goes out. Null when `at` is not a date.
 */
export function clockTime(
  at: string | undefined,
  { timeZone, hourCycle }: ReaderClock,
  {
    sentAt = new Date(),
    locale = new Intl.DateTimeFormat().resolvedOptions().locale,
  }: { sentAt?: Date; locale?: string } = {}
): string | null {
  const date = toDate(at);
  if (!date) return null;
  try {
    return zonedTime(date, sentAt, timeZone ?? "UTC", hourCycle, locale);
  } catch {
    return zonedTime(date, sentAt, "UTC", hourCycle, locale);
  }
}
