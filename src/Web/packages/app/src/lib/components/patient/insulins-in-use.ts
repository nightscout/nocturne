import { InsulinRole, type PatientInsulin } from "#lib/api/index.js";
import { reportDay, reportToday } from "#lib/reports/report-day.js";

/**
 * The insulins a long-acting injection at an instant can be linked to: the basal ones in use on its
 * day in the person's time zone, first and last day included. The API refuses the others. One that
 * is no longer in use, but has no last day, ended on an unknown day before today.
 */
export function basalInsulinsInUse(insulins: PatientInsulin[], mills: number): PatientInsulin[] {
  const day = reportDay(new Date(mills));
  const isPast = day < reportToday();
  return insulins.filter(
    ({ role, startDate, endDate, isCurrent }) =>
      (role === InsulinRole.Basal || role === InsulinRole.Both) &&
      (!startDate || startDate.slice(0, 10) <= day) &&
      (endDate ? day <= endDate.slice(0, 10) : isCurrent || isPast)
  );
}
