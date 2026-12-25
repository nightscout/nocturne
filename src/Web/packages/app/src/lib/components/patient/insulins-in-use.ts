import { InsulinRole, type PatientInsulin } from "#lib/api/index.js";
import { reportDay, reportToday } from "#lib/reports/report-day.js";

const MAX_UTC_OFFSET_MINUTES = 14 * 60;

/**
 * The day of an injection as the API finds it: by the offset it is sent with, else in the person's
 * time zone. The API also knows the zones the person was in before, which are not known here.
 */
function injectionDay(mills: number, utcOffset: number | undefined): string {
  if (utcOffset == null || Math.abs(utcOffset) > MAX_UTC_OFFSET_MINUTES) {
    return reportDay(new Date(mills));
  }
  return new Date(mills + utcOffset * 60_000).toISOString().slice(0, 10);
}

/**
 * The insulins a long-acting injection can be linked to: the basal ones in use on its day, first
 * and last day included. The API refuses the others. One that is no longer in use, but has no last
 * day, ended on an unknown day before today.
 */
export function basalInsulinsInUse(
  insulins: PatientInsulin[],
  mills: number,
  utcOffset?: number
): PatientInsulin[] {
  const day = injectionDay(mills, utcOffset);
  const isPast = day < reportToday();
  return insulins.filter(
    ({ role, startDate, endDate, isCurrent }) =>
      (role === InsulinRole.Basal || role === InsulinRole.Both) &&
      (!startDate || startDate.slice(0, 10) <= day) &&
      (endDate ? day <= endDate.slice(0, 10) : isCurrent || isPast)
  );
}
