import type { RouteId } from "$app/types";
import { isRefusal } from "#lib/forms/submit-error.js";
import type { DataOverviewYearsResponse, YearSummaryResponse } from "#lib/api/index.js";

/** The reads the year overview opens with, each null where it failed: the page then asks itself. */
export interface YearOverviewOpening {
  year: number;
  servedAt: number;
  years: Promise<DataOverviewYearsResponse | null>;
  summary: Promise<YearSummaryResponse | null>;
}

/**
 * Starts the reads the requested page opens with, so their answers follow the document: the browser
 * could only ask for them once its scripts run. Null for a page that has none, a viewer who may not
 * see it, and a data request, whose page asks itself.
 *
 * The authenticated layout calls this, not the page: a server load of its own would hold every
 * client navigation to the page for a round trip.
 */
export function startPageOpening(
  locals: Pick<App.Locals, "apiClient" | "isAuthenticated" | "isShareHost">,
  routeId: RouteId | null,
  isDataRequest: boolean
): YearOverviewOpening | null {
  if (isDataRequest || !(locals.isAuthenticated || locals.isShareHost)) return null;
  if (routeId !== "/(authenticated)/reports/year-overview") return null;

  const { dataOverview } = locals.apiClient;
  const year = new Date().getFullYear();
  return {
    year,
    servedAt: Date.now(),
    years: orNull(dataOverview.getAvailableYears()),
    summary: orNull(dataOverview.getYearSummary(year)),
  };
}

function orNull<T>(read: Promise<T>): Promise<T | null> {
  return read.catch((err: unknown) => {
    if (!isRefusal(err)) console.error("Error loading what the page opens with:", err);
    return null;
  });
}
