import { resolve } from "$app/paths";
import { page } from "$app/state";
import { canOpenReport, reportViewer } from "#lib/navigation/report-navigation.svelte.js";
import { reportDay } from "#lib/reports/report-day.js";

const PATH = "/reports/day-in-review";

/**
 * The address of Day in Review on the patient's day of a time, on a day given by its name
 * (`YYYY-MM-DD`), or on today when there is none.
 */
export function dayInReviewHref(at?: Date | number | string): string {
  if (at === undefined) return resolve("reports/day-in-review");
  const day = typeof at === "string" ? at : reportDay(new Date(at));
  return resolve(`reports/day-in-review?date=${day}`);
}

/**
 * The address a chart's time label links to. Undefined for a viewer who may not open the report,
 * and on the report itself, whose chart shows that day already.
 */
export function chartTimeHref(): ((time: Date | undefined) => string) | undefined {
  if (page.url.pathname === dayInReviewHref()) return undefined;
  return canOpenReport(PATH, reportViewer(page.data)) ? dayInReviewHref : undefined;
}
