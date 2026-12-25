import { WidgetId, type MultiPeriodStatistics } from "@nocturne/api-client";
import { MAX_TOP_WIDGETS, knownTopWidgets } from "./top-widget-ids";

/** The periods the dashboard's statistics tiles show. */
export type DashboardStatistics = Pick<MultiPeriodStatistics, "lastDay" | "last90Days">;

const STATISTICS_WIDGETS: readonly string[] = [
  WidgetId.TirChart,
  WidgetId.Tdd,
  WidgetId.DailySummary,
];

/** Whether the grid of these widgets has a tile that shows {@link DashboardStatistics}. */
export function showsStatistics(widgets: readonly string[]): boolean {
  return knownTopWidgets(widgets)
    .slice(0, MAX_TOP_WIDGETS)
    .some((id) => STATISTICS_WIDGETS.includes(id));
}

/** The other periods are left out of what the document carries. */
export function dashboardStatisticsOf(statistics: MultiPeriodStatistics): DashboardStatistics {
  return { lastDay: statistics.lastDay, last90Days: statistics.last90Days };
}
