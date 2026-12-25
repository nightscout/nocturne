import { resolve } from "$app/paths";
import { page } from "$app/state";
import { visibleReportCategories } from "#lib/navigation/report-navigation.svelte.js";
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
  const offered = visibleReportCategories({
    grantedScopes: page.data.effectivePermissions ?? [],
    anonymous: !page.data.user,
  }).some((category) => category.reports.some((report) => report.href === PATH));
  return offered ? dayInReviewHref : undefined;
}
