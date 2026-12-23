import { isRedirect } from "@sveltejs/kit";
import type { RouteId } from "$app/types";
import { isRefusal } from "#lib/forms/submit-error.js";
import { DiabetesPopulation } from "#lib/api/index.js";
import {
  getAvailableYears,
  getYearSummary,
} from "#lib/api/generated/dataOverviews.generated.remote.js";
import {
  getHourlyPatterns,
  getRangeAnalytics,
  getWeekdayAverages,
} from "#lib/api/generated/statistics.generated.remote.js";
import { getPatientTimeZone } from "#lib/api/report-range.js";
import {
  getBasalAnalysisReport,
  getDailyBasalBolusReport,
  getHourlyDeliveryReport,
  getInsulinDeliveryReport,
  getReadingCount,
  getReportDays,
  getReportRange,
  getSiteChangeImpactReport,
} from "#lib/api/reports.remote.js";
import type { DateRangeInput } from "#lib/hooks/date-params.svelte.js";
import type { ReportWindow } from "#lib/hooks/report-range-read.js";
import { withinLimit } from "#lib/server/document-limit.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import { resolveDayRange, type DayRangeStrings } from "#lib/utils/date-range.js";

/** Records a read under the key the page looks it up by. */
type Send = <A extends object, T>(name: string, query: (arg: A) => PromiseLike<T>, arg: A) => void;

interface ReportReads {
  /** The window the report shows when its address names none. */
  defaultDays: number;
  /** The reads over the picked range, which the page passes as it is or as its two days. */
  range?: (send: Send, input: DateRangeInput, days: DayRangeStrings) => void;
  /** The reads over the instants the range spans. */
  window?: (send: Send, window: ReportWindow) => void;
}

/**
 * What each report asks for as it opens. A read the page asks with another argument is a read
 * nobody uses, and the page then asks itself.
 */
const REPORTS: Partial<Record<RouteId, ReportReads>> = {
  "/(authenticated)/reports/executive-summary": {
    defaultDays: 14,
    range: (send, input) => send("getReadingCount", getReadingCount, input),
    window: (send, window) => send("getRangeAnalytics", getRangeAnalytics, window),
  },
  "/(authenticated)/reports/glucose-distribution": {
    defaultDays: 14,
    window: (send, window) => send("getRangeAnalytics", getRangeAnalytics, window),
  },
  "/(authenticated)/reports/agp": {
    defaultDays: 14,
    range: (send, input) => send("getReportDays", getReportDays, input),
    window: (send, window) =>
      send("getRangeAnalytics", getRangeAnalytics, {
        ...window,
        population: DiabetesPopulation.Type1Adult,
      }),
  },
  "/(authenticated)/reports/hourly-stats": {
    defaultDays: 14,
    window: (send, window) => send("getHourlyPatterns", getHourlyPatterns, window),
  },
  "/(authenticated)/reports/week-to-week": {
    defaultDays: 7,
    window: (send, window) => send("getWeekdayAverages", getWeekdayAverages, window),
  },
  "/(authenticated)/reports/insulin-delivery": {
    defaultDays: 30,
    range: (send, _, days) => {
      send("getDailyBasalBolusReport", getDailyBasalBolusReport, days);
      send("getInsulinDeliveryReport", getInsulinDeliveryReport, days);
      send("getHourlyDeliveryReport", getHourlyDeliveryReport, days);
    },
  },
  "/(authenticated)/reports/basal-analysis": {
    defaultDays: 14,
    range: (send, _, days) => {
      send("getHourlyDeliveryReport", getHourlyDeliveryReport, days);
      send("getBasalAnalysisReport", getBasalAnalysisReport, days);
    },
  },
  "/(authenticated)/reports/site-change-impact": {
    defaultDays: 30,
    range: (send, input) => send("getSiteChangeImpactReport", getSiteChangeImpactReport, input),
  },
};

type Opened = { key: string; answer: Promise<unknown> }[];

/**
 * Starts the reads the requested page opens with, so their answers follow the document: the browser
 * could only ask for them once its scripts run. Null for a page that has none, a viewer who may not
 * see it, and a data request, whose page asks itself. It settles once every read has started, which
 * for a report is when its range is known or takes too long, and never rejects.
 *
 * The authenticated layout calls this, not the page: a server load of its own would hold every
 * client navigation to the page for a round trip.
 */
export async function startPageOpening(
  locals: Pick<App.Locals, "isAuthenticated" | "isShareHost">,
  routeId: RouteId | null,
  search: URLSearchParams,
  isDataRequest: boolean
): Promise<PageOpening | null> {
  if (isDataRequest || !routeId || !(locals.isAuthenticated || locals.isShareHost)) return null;

  const opened: Opened = [];
  const send: Send = (name, query, arg) => {
    opened.push({ key: openingKey(name, arg), answer: orNull(query(arg)) });
  };
  const servedAt = Date.now();
  if (routeId === "/(authenticated)/reports/year-overview") {
    send("getAvailableYears", () => getAvailableYears(), {});
    send("getYearSummary", getYearSummary, { year: new Date(servedAt).getFullYear() });
  } else {
    const report = REPORTS[routeId];
    if (!report) return null;
    // Without its range in time, the page asks for all of it.
    if (!(await withinLimit(openReport(report, search, send)))) return null;
  }
  return {
    servedAt,
    answers: Object.fromEntries(opened.map(({ key, answer }) => [key, answer])),
  };
}

/** Whether every read of the report has started. */
async function openReport(report: ReportReads, search: URLSearchParams, send: Send) {
  const timeZone = await orNull(getPatientTimeZone());
  const input = pickedRange(search, report.defaultDays, timeZone ?? "UTC");
  report.range?.(send, input, resolveDayRange(input, report.defaultDays, timeZone ?? "UTC"));
  if (!report.window) return true;

  send("getReportRange", getReportRange, input);
  const range = await orNull(getReportRange(input));
  if (range) report.window(send, { startDate: range.startDate, endDate: range.endDate });
  return true;
}

/** The range the page takes from its address, as `useDateParams` reads it. */
function pickedRange(search: URLSearchParams, defaultDays: number, timeZone: string) {
  const days = Number(search.get("days")) || undefined;
  const from = search.get("from") || undefined;
  const to = search.get("to") || undefined;
  const chosen = search.get("isDefault") === "false" || (!days && from && to);
  if ((!chosen && days !== defaultDays) || !(days || from || to))
    return { days: defaultDays, ...resolveDayRange(null, defaultDays, timeZone) };
  return { days, from, to };
}

function orNull<T>(read: PromiseLike<T>): Promise<T | null> {
  return Promise.resolve(read).catch((err: unknown) => {
    if (!isRefusal(err) && !isRedirect(err))
      console.error("Error loading what the page opens with:", err);
    return null;
  });
}
