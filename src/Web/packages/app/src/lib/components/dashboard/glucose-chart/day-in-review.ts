import { resolve } from "$app/paths";
import { page } from "$app/state";
import { canOpenReport, reportViewer } from "#lib/navigation/report-navigation.svelte.js";
import { toDayString } from "#lib/utils/date-range.js";

const PATH = "/reports/day-in-review";

/** The address of Day in Review on the day of a time, or on today when there is none. */
export function dayInReviewHref(time?: Date | number): string {
  return resolve(
    time === undefined ? "reports/day-in-review" : `reports/day-in-review?date=${toDayString(time)}`
  );
}

/**
 * The address a chart's time label links to. Undefined for a viewer who may not open the report,
 * and on the report itself, whose chart shows that day already.
 */
export function chartTimeHref(): ((time: Date | undefined) => string) | undefined {
  if (page.url.pathname === dayInReviewHref()) return undefined;
  return canOpenReport(PATH, reportViewer(page.data)) ? dayInReviewHref : undefined;
}
