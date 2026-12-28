import type { DailySummaryDay, SensorRangeShare } from "#lib/api/index.js";

/** One day cell of the year-overview heatmap, as the page derives it. */
export interface YearCalendarDatum {
  date: Date;
  value: number | null;
  totalCount: number;
  filteredCount: number;
  averageGlucoseMgdl: number | null;
  /** How much of the day the sensor showed LOW or HIGH, which makes the average an estimate. */
  outsideSensorRange: SensorRangeShare | undefined;
  totalBolusUnits: number | null;
  totalBasalUnits: number | null;
  basalScheduleMissingHours: number;
  basalScheduleWithheldHours: number;
  totalDailyDose: number | null;
  totalCarbs: number | null;
  timeInRangePercent: number | null;
  counts: Record<string, number>;
  dateString: string;
}

export type { DailySummaryDay };
