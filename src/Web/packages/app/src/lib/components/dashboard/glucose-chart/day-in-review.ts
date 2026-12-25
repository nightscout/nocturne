import { resolve } from "$app/paths";
import { page } from "$app/state";
import { visibleReportCategories } from "#lib/navigation/report-navigation.svelte.js";
import { toDayString } from "#lib/utils/date-range.js";

const PATH = "/reports/day-in-review";

/** Whether the viewer of the page on screen is offered the report at `path`. */
function offered(path: string): boolean {
  return visibleReportCategories({
    grantedScopes: page.data.effectivePermissions ?? [],
    anonymous: !page.data.user,
    share: !!page.data.isShareHost,
  }).some((category) => category.reports.some((report) => report.href === path));
}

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
  return offered(PATH) ? dayInReviewHref : undefined;
}

export interface DayReport {
  opens: "review" | "readings";
  /** The report's address on a calendar day, YYYY-MM-DD. */
  href: (day: string) => string;
}

/**
 * The closest look at one day that the viewer may open: Day in Review, or the day's readings, which
 * need only glucose. Undefined for a viewer who may open neither.
 */
export function dayReport(): DayReport | undefined {
  if (offered(PATH))
    return { opens: "review", href: (day) => resolve(`reports/day-in-review?date=${day}`) };
  if (offered("/reports/readings"))
    return {
      opens: "readings",
      href: (day) => resolve(`reports/readings?from=${day}&to=${day}&isDefault=false`),
    };
  return undefined;
}
