/**
 * The calendar a report's own days are cut on, in the page. The server cuts them on the patient's
 * zone (`resolveReportRange`), which can be on another date than the viewer's, so the page takes
 * its "today" and its day bounds from here.
 */
import { fromDate, getLocalTimeZone, parseDate, toCalendarDate } from "@internationalized/date";
import { page } from "$app/state";
import {
  isTimeZone,
  resolveDayRange,
  startOfDay,
  type DayRangeStrings,
} from "#lib/utils/date-range.js";

/** The patient's zone, or the viewer's own where the shell could not read it. */
export function reportTimeZone(): string {
  const zone: unknown = page.data.reportTimeZone;
  return typeof zone === "string" && isTimeZone(zone) ? zone : getLocalTimeZone();
}

/** The patient's current calendar day, `YYYY-MM-DD`. */
export function reportToday(): string {
  return resolveDayRange(null, 1, reportTimeZone()).to;
}

/** The patient's calendar day an instant is in, `YYYY-MM-DD`. */
export function reportDay(at: Date): string {
  return toCalendarDate(fromDate(at, reportTimeZone())).toString();
}

/** The instants an inclusive range of the patient's days spans; `to` is the first one after it. */
export function reportInstants(days: DayRangeStrings): { from: Date; to: Date } {
  const after = parseDate(days.to).add({ days: 1 }).toString();
  return {
    from: startOfDay(days.from, reportTimeZone()),
    to: startOfDay(after, reportTimeZone()),
  };
}

/** A calendar year of the patient's days, with the year as its name. */
export function reportYear(year: number): { from: Date; to: Date; label: string } {
  return {
    ...reportInstants({ from: `${year}-01-01`, to: `${year}-12-31` }),
    label: String(year),
  };
}
