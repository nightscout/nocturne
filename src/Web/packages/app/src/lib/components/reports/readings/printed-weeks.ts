import { getChartData } from "#lib/api/chart-data.remote.js";
import { fresh } from "#lib/api/fresh-query.js";
import { getReportRange } from "#lib/api/reports.remote.js";
import { chartWindow } from "#lib/components/dashboard/glucose-chart/engine/chart-window.js";
import type { ChartRead } from "#lib/utils/chart-read.js";
import { daysBetween, type DayRangeStrings } from "#lib/utils/date-range.js";

const DAYS_PER_CHART = 7;

/** One printed chart's days, the instants they span in the patient's zone, and what it draws. */
export interface PrintedWeek {
  days: DayRangeStrings;
  dateRange: { from: string; to: string };
  chart: ChartRead;
}

/** `range` in runs of seven days from its first day. The last run holds the days that are left. */
export function weeksOf(range: DayRangeStrings): DayRangeStrings[] {
  const days = daysBetween(range.from, range.to);
  return Array.from({ length: Math.ceil(days.length / DAYS_PER_CHART) }, (_, week) => {
    const run = days.slice(week * DAYS_PER_CHART, (week + 1) * DAYS_PER_CHART);
    return { from: run[0], to: run[run.length - 1] };
  });
}

/**
 * Reads every chart a period longer than seven days prints as, one after the other, so a long
 * period does not send all its reads at once. Ends early, with null, once `isCurrent` says the page
 * moved on.
 */
export async function readPrintedWeeks(
  range: DayRangeStrings,
  isCurrent: () => boolean
): Promise<PrintedWeek[] | null> {
  const weeks: PrintedWeek[] = [];
  for (const days of weeksOf(range)) {
    const { startDate, endDate } = await fresh(getReportRange(days));
    if (!isCurrent()) return null;
    const instants = { from: new Date(startDate), to: new Date(endDate) };
    const chart = await fresh(getChartData(chartWindow(instants)));
    if (!isCurrent()) return null;
    weeks.push({ days, dateRange: { from: startDate, to: endDate }, chart });
  }
  return weeks;
}
