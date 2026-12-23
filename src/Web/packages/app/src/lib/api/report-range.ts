/**
 * Server-side resolution of a report's date range.
 *
 * A report's "day" is the patient's day, so the day boundaries are computed on the patient's
 * calendar rather than the container's — see `#lib/server/patient-timezone.js`. The window is
 * inclusive: it runs from midnight opening `from` to the last millisecond of `to`, both read in
 * that timezone.
 */
import { z } from "zod";
import { error } from "@sveltejs/kit";
import { getRequestEvent } from "$app/server";
import { getLocalDayBoundariesUtc } from "#lib/utils/timezone.js";
import {
  dayCount,
  daysBetween,
  exceedsDaySpan,
  MAX_RANGE_DAYS,
  resolveDayRange,
} from "#lib/utils/date-range.js";
import { resolvePatientTimeZone } from "#lib/server/patient-timezone.js";
import { dateRangeTooLong, invalidDate } from "#lib/api/remote-messages.svelte.js";

/**
 * Input schema for date range queries. Uses nullish() to accept both null and undefined, matching
 * the date-params hook which uses nullable defaults for runed compatibility.
 */
export const DateRangeSchema = z.object({
  days: z.number().nullish(),
  from: z.string().nullish(),
  to: z.string().nullish(),
});

export type DateRangeInput = z.infer<typeof DateRangeSchema>;

export interface ReportRange {
  /** ISO 8601 UTC instant at which the patient's first day begins. */
  startDate: string;
  /** ISO 8601 UTC instant of the last millisecond of the patient's last day. */
  endDate: string;
  /** Calendar days the window covers, counting both end days. */
  dayCount: number;
  /** The patient's IANA zone, or null when no source names one. */
  timeZone: string | null;
  /** Every `YYYY-MM-DD` day the window covers, in patient-calendar order. */
  days: string[];
}

/**
 * The patient's configured IANA timezone, or null when no source names one. See
 * `#lib/server/patient-timezone.js` for where it comes from and what null means.
 */
export async function getPatientTimeZone(): Promise<string | null> {
  return resolvePatientTimeZone(getRequestEvent().locals);
}

/** The patient's current calendar day as `YYYY-MM-DD`, in the zone a report's days are cut in. */
export async function resolvePatientToday(): Promise<string> {
  return dayIn(await getPatientTimeZone());
}

/** The calendar day it is now in `timeZone`, UTC when none is named. */
function dayIn(timeZone: string | null): string {
  return resolveDayRange(null, 1, timeZone ?? "UTC").to;
}

/** True when the last day of a resolved range is the patient's today or later. */
export function reachesToday(range: Pick<ReportRange, "days" | "timeZone">): boolean {
  const today = dayIn(range.timeZone);
  return range.days.some((day) => day >= today);
}

/** Resolve a report window against the patient's timezone. */
export async function resolveReportRange(
  input?: DateRangeInput | null,
  defaultDays = 7
): Promise<ReportRange> {
  const timeZone = await getPatientTimeZone();
  const { from, to } = resolveDayRange(input, defaultDays, timeZone ?? "UTC");

  if (exceedsDaySpan(from, to, MAX_RANGE_DAYS)) {
    throw error(400, dateRangeTooLong());
  }

  const { start: startDate } = getLocalDayBoundariesUtc(from, timeZone);
  const { end: endDate } = getLocalDayBoundariesUtc(to, timeZone);

  if (isNaN(startDate.getTime()) || isNaN(endDate.getTime())) {
    throw error(400, invalidDate());
  }

  return {
    startDate: startDate.toISOString(),
    endDate: endDate.toISOString(),
    dayCount: dayCount(from, to),
    timeZone,
    days: daysBetween(from, to),
  };
}
