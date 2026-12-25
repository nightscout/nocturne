import { isRedirect } from "@sveltejs/kit";
import type { RouteId } from "$app/types";
import { isRefusal } from "#lib/forms/submit-error.js";
import { DiabetesPopulation, SleepSource, type DataOverviewYearsResponse } from "#lib/api/index.js";
import { getActogramRange } from "#lib/api/actogram.remote.js";
import { getChartData } from "#lib/api/chart-data.remote.js";
import { getBatteryReportData } from "#lib/api/battery.remote.js";
import { getSuggestions as getCompressionLowSuggestions } from "#lib/api/generated/compressionLows.generated.remote.js";
import {
  getAvailableYears,
  getEHbA1cTimeline,
  getYearSummary,
} from "#lib/api/generated/dataOverviews.generated.remote.js";
import {
  getDailyProfile,
  getEnvelope,
  getEventResponse,
  getLoopHealth,
  getPredictionAccuracy,
  getRecurringEvents,
  getSettingsEvidence,
} from "#lib/api/generated/loopAnalysis.generated.remote.js";
import { getAll as getLabResults } from "#lib/api/generated/labHbA1cs.generated.remote.js";
import { getActiveSchedules } from "#lib/api/generated/profiles.generated.remote.js";
import { getRejectedUploads } from "#lib/api/generated/rejectedUploads.generated.remote.js";
import { getAll as getSensorGlucose } from "#lib/api/generated/sensorGlucoses.generated.remote.js";
import { getSingleNightByDate } from "#lib/api/generated/sleepReports.generated.remote.js";
import {
  getAidSystemMetrics,
  getHourlyInsulinDelivery,
  getHourlyPatterns,
  getInsulinDeliveryStatistics,
  getRangeAnalytics,
  getTimeInRangeTrend,
  getWeekdayAverages,
} from "#lib/api/generated/statistics.generated.remote.js";
import { getPatientTimeZone } from "#lib/api/report-range.js";
import {
  getBasalAnalysisReport,
  getDailyBasalBolusReport,
  getDataQualityReport,
  getErroneousReadingsReport,
  getGlucoseGapsReport,
  getHourlyDeliveryReport,
  getInsulinDeliveryReport,
  getReadingCount,
  getReportDays,
  getReportRange,
  getReportsToday,
  getSiteChangeImpactReport,
  getSleepTrends,
} from "#lib/api/reports.remote.js";
import { getDayInReviewData } from "#routes/(authenticated)/reports/day-in-review/data.remote.js";
import { getTreatmentsData } from "#routes/(authenticated)/reports/treatments/data.remote.js";
import { chartWindow } from "#lib/components/dashboard/glucose-chart/engine/chart-window.js";
import {
  eventResponseQuery,
  readEventResponse,
} from "#lib/components/reports/loop-analysis/event-response-filter.js";
import {
  dailyProfileQuery,
  readLoopAnalysisFilter,
} from "#lib/components/reports/loop-analysis/loop-analysis-filter.js";
import { reportsOverviewScopes } from "#lib/navigation/report-navigation.svelte.js";
import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
import { enumValue } from "#lib/components/ui/enum-value.js";
import type { DateRangeInput } from "#lib/hooks/date-params.svelte.js";
import type { ReportWindow } from "#lib/hooks/report-range-read.js";
import { resolveTrendChoice } from "#lib/reports/trend-choice.js";
import { withinLimit } from "#lib/server/document-limit.js";
import { pulseUntil } from "#lib/server/document-pulse.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import {
  dayPart,
  isDayString,
  resolveDayRange,
  type DayRangeStrings,
} from "#lib/utils/date-range.js";
import { getLocalDayBoundariesUtc } from "#lib/utils/timezone.js";

/** Records a read under the key the page looks it up by. */
type Send = <A extends object, T>(name: string, query: (arg: A) => PromiseLike<T>, arg: A) => void;

interface ReportReads {
  /** The window the report shows when its address names none. */
  defaultDays: number;
  /**
   * What the viewer must hold, where the page withholds its reads from one who does not. A share
   * link's scopes are not on `locals`, so there the page asks for itself.
   */
  scopes?: readonly string[];
  /** The reads over the picked range, which the page passes as it is or as its two days. */
  range?: (
    send: Send,
    input: DateRangeInput,
    days: DayRangeStrings,
    search: URLSearchParams,
    timeZone: string
  ) => void;
  /**
   * How the page asks for the range: with the name of its default window, or by its two days alone.
   * Without it, the range is asked for as it was picked.
   */
  rangeBy?: "default" | "days";
  /** The reads over the instants the range spans. */
  window?: (send: Send, window: ReportWindow) => void;
}

const RANGE_SUMMARY: ReportReads = {
  defaultDays: 14,
  range: (send, input) => send("getReadingCount", getReadingCount, input),
  window: (send, window) => send("getRangeAnalytics", getRangeAnalytics, window),
};

const ACTOGRAM: ReportReads = {
  defaultDays: 14,
  range: (send, _, days) => send("getActogramRange", getActogramRange, days),
};

/** The reads of the reports that cover no picked range. */
const REPORTS_WITHOUT_RANGE: Partial<
  Record<RouteId, (send: Send, params: { date?: string }, search: URLSearchParams) => void>
> = {
  "/(authenticated)/reports/trends": (send, _, search) =>
    send(
      "getTimeInRangeTrend",
      getTimeInRangeTrend,
      resolveTrendChoice(search.get("period"), search.get("by"))
    ),
  "/(authenticated)/reports/year-overview": (send) => {
    send("getAvailableYears", () => getAvailableYears(), {});
    send("getYearSummary", getYearSummary, { year: new Date().getFullYear() });
  },
  "/(authenticated)/reports/comparison": (send) =>
    send("getReportsToday", () => getReportsToday(), {}),
  "/(authenticated)/reports/ehba1c": (send) => {
    const years = Promise.resolve(getAvailableYears());
    send("getAvailableYears", () => years, {});
    send("getLabResults", () => getLabResults(), {});
    send("getEHbA1cTimelines", () => years.then(readTimelines), {});
  },
  "/(authenticated)/reports/sleep/[date]": (send, { date = "" }) =>
    send("getSingleNightByDate", () => getSingleNightByDate(date), { date }),
  "/(authenticated)/reports/data-quality": (send) => {
    send("getCompressionLowSuggestions", getCompressionLowSuggestions, {});
    send("getRejectedUploads", getRejectedUploads, { limit: 1 });
  },
  "/(authenticated)/reports/data-quality/compression-lows": (send) =>
    send("getCompressionLowSuggestions", getCompressionLowSuggestions, {}),
  "/(authenticated)/reports/data-quality/rejected-uploads": (send) =>
    send("getRejectedUploads", getRejectedUploads, { limit: 25, offset: 0 }),
};

type LoopAnalysisQuery = ReturnType<typeof dailyProfileQuery>;

/** A Loop Analysis page: the envelope its layout reads, and what the page adds to it. */
function loopAnalysis(
  page: (send: Send, query: LoopAnalysisQuery, search: URLSearchParams) => void
): ReportReads {
  return {
    defaultDays: 14,
    range: (send, _, { from, to }, search) => {
      const query = dailyProfileQuery(readLoopAnalysisFilter(search), {
        startDate: from,
        endDate: to,
      });
      send("getEnvelope", getEnvelope, query);
      page(send, query, search);
    },
  };
}

/**
 * What each report asks for as it opens. A read the page asks with another argument is a read
 * nobody uses, and the page then asks itself.
 */
const REPORTS: Partial<Record<RouteId, ReportReads>> = {
  "/(authenticated)/reports": { ...RANGE_SUMMARY, scopes: reportsOverviewScopes },
  "/(authenticated)/reports/executive-summary": RANGE_SUMMARY,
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
  "/(authenticated)/reports/idp": {
    defaultDays: 14,
    rangeBy: "default",
    window: (send, window) => {
      const between = { from: window.startDate, to: window.endDate };
      send("getSensorGlucose", getSensorGlucose, {
        ...between,
        limit: 1,
        offset: 0,
        includeTotal: true,
      });
      send("getHourlyInsulinDelivery", getHourlyInsulinDelivery, window);
      send("getInsulinDeliveryStatistics", getInsulinDeliveryStatistics, window);
      send("getActiveSchedules", getActiveSchedules, between);
      send("getRangeAnalytics", getRangeAnalytics, window);
      send("getAidSystemMetrics", getAidSystemMetrics, window);
    },
  },
  "/(authenticated)/reports/readings": {
    defaultDays: 7,
    rangeBy: "days",
    window: (send, { startDate, endDate }) =>
      send(
        "getChartData",
        getChartData,
        chartWindow({ from: new Date(startDate), to: new Date(endDate) })
      ),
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
  "/(authenticated)/reports/heart-rate": ACTOGRAM,
  "/(authenticated)/reports/steps": ACTOGRAM,
  "/(authenticated)/reports/sleep": {
    defaultDays: 14,
    // Not the actogram: arriving together, it is drawn first and holds the figures back.
    range: (send, input, _, search) => {
      const source = enumValue(SleepSource, search.get("source") ?? "");
      send("getSleepTrends", getSleepTrends, { ...input, source });
    },
  },
  "/(authenticated)/reports/treatments": {
    defaultDays: 7,
    range: (send, input) => send("getTreatmentsData", getTreatmentsData, input),
  },
  "/(authenticated)/reports/battery": {
    defaultDays: 7,
    range: (send, _, days) =>
      send("getBatteryReportData", getBatteryReportData, { ...days, cycleLimit: 50 }),
  },
  "/(authenticated)/reports/day-in-review": {
    defaultDays: 1,
    range: (send, _, { to: today }, search, timeZone) => {
      const asked = search.get("date");
      const date = isDayString(asked) ? dayPart(asked) : today;
      const { start, end } = getLocalDayBoundariesUtc(date, timeZone);
      send("getDayInReviewData", () => getDayInReviewData(date), { date });
      send("getChartData", getChartData, chartWindow({ from: start, to: end }));
    },
  },
  "/(authenticated)/reports/data-quality/cgm-comparison": {
    defaultDays: 14,
    window: (send, window) => send("getRangeAnalytics", getRangeAnalytics, window),
  },
  "/(authenticated)/reports/data-quality/erroneous-readings": {
    defaultDays: 14,
    range: (send, input) => send("getErroneousReadingsReport", getErroneousReadingsReport, input),
  },
  "/(authenticated)/reports/data-quality/gaps": {
    defaultDays: 14,
    range: (send, input) => send("getGlucoseGapsReport", getGlucoseGapsReport, input),
  },
  "/(authenticated)/reports/data-quality/sensor-integrity": {
    defaultDays: 14,
    range: (send, input) => send("getDataQualityReport", getDataQualityReport, input),
  },
  "/(authenticated)/reports/loop-analysis/daily-profile": loopAnalysis((send, query) =>
    send("getDailyProfile", getDailyProfile, query)
  ),
  "/(authenticated)/reports/loop-analysis/loop-health": loopAnalysis((send, query) =>
    send("getLoopHealth", getLoopHealth, query)
  ),
  "/(authenticated)/reports/loop-analysis/meals-and-events": loopAnalysis((send, query, search) =>
    send("getEventResponse", getEventResponse, eventResponseQuery(query, readEventResponse(search)))
  ),
  "/(authenticated)/reports/loop-analysis/prediction-accuracy": loopAnalysis((send, query) =>
    send("getPredictionAccuracy", getPredictionAccuracy, query)
  ),
  "/(authenticated)/reports/loop-analysis/recurring-events": loopAnalysis((send, query) =>
    send("getRecurringEvents", getRecurringEvents, query)
  ),
  "/(authenticated)/reports/loop-analysis/settings-evidence": loopAnalysis((send, query) =>
    send("getSettingsEvidence", getSettingsEvidence, query)
  ),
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
  locals: Pick<App.Locals, "isAuthenticated" | "isShareHost" | "effectivePermissions">,
  routeId: RouteId | null,
  search: URLSearchParams,
  isDataRequest: boolean,
  params: { date?: string } = {}
): Promise<PageOpening | null> {
  if (isDataRequest || !routeId || !(locals.isAuthenticated || locals.isShareHost)) return null;

  const opened: Opened = [];
  const send: Send = (name, query, arg) => {
    opened.push({ key: openingKey(name, arg), answer: orNull(query(arg)) });
  };
  const servedAt = Date.now();
  const readWithoutRange = REPORTS_WITHOUT_RANGE[routeId];
  if (readWithoutRange) {
    readWithoutRange(send, params, search);
  } else {
    const report = REPORTS[routeId];
    if (!report || !satisfiesAllScopes(locals.effectivePermissions ?? [], report.scopes ?? [])) {
      return null;
    }
    // Without its range in time, the page asks for all of it.
    if (!(await withinLimit(openReport(report, search, send)))) return null;
  }
  return {
    servedAt,
    answers: Object.fromEntries(opened.map(({ key, answer }) => [key, answer])),
    pulse: pulseUntil(opened.map(({ answer }) => answer)),
  };
}

/** The timeline of each year with data, or of this year when none has any. */
function readTimelines({ years }: DataOverviewYearsResponse) {
  return Promise.all(
    (years?.length ? years : [new Date().getFullYear()]).map((year) => getEHbA1cTimeline({ year }))
  );
}

/** Whether every read of the report has started. */
async function openReport(report: ReportReads, search: URLSearchParams, send: Send) {
  const timeZone = (await orNull(getPatientTimeZone())) ?? "UTC";
  const input = pickedRange(search, report.defaultDays, timeZone);
  const days = resolveDayRange(input, report.defaultDays, timeZone);
  report.range?.(send, input, days, search, timeZone);
  if (!report.window) return true;

  const asked =
    report.rangeBy === "days"
      ? days
      : report.rangeBy === "default"
        ? { ...input, defaultDays: report.defaultDays }
        : input;
  send("getReportRange", getReportRange, asked);
  const range = await orNull(getReportRange(asked));
  if (range) report.window(send, { startDate: range.startDate, endDate: range.endDate });
  return true;
}

/** The range the page takes from its address, with the days it resolves to, as `useDateParams` does. */
function pickedRange(search: URLSearchParams, defaultDays: number, timeZone: string) {
  const days = Number(search.get("days")) || undefined;
  const from = search.get("from") || undefined;
  const to = search.get("to") || undefined;
  const chosen = search.get("isDefault") === "false" || (!days && from && to);
  if ((!chosen && days !== defaultDays) || !(days || from || to))
    return { days: defaultDays, ...resolveDayRange(null, defaultDays, timeZone) };
  return { days, ...resolveDayRange({ days, from, to }, defaultDays, timeZone) };
}

function orNull<T>(read: PromiseLike<T>): Promise<T | null> {
  return Promise.resolve(read).catch((err: unknown) => {
    if (!isRefusal(err) && !isRedirect(err))
      console.error("Error loading what the page opens with:", err);
    return null;
  });
}
