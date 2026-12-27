import { TrendBucketSize, type TimeInRangeTrendBucket } from "#lib/api/index.js";
import { startOfDay } from "#lib/utils/date-range.js";
import {
  formatMediumDate,
  formatMediumDateRange,
  formatMonthLabel,
  formatMonthYear,
  formatShortDate,
} from "#lib/utils/formatting.js";

/** A bucket's own days in full: a date, the first and last day of a week, or a month and its year. */
export function bucketName(bucket: TimeInRangeTrendBucket, size: TrendBucketSize): string {
  const first = startOfDay(bucket.firstDay ?? "");
  if (size === TrendBucketSize.Month) return formatMonthYear(first);
  if (size === TrendBucketSize.Day) return formatMediumDate(first);
  return formatMediumDateRange(first, startOfDay(bucket.lastDay ?? ""));
}

/** What the axis writes under the bar that starts on `firstDay`. */
export function bucketAxisLabel(firstDay: string, size: TrendBucketSize): string {
  const first = startOfDay(firstDay);
  return size === TrendBucketSize.Month ? formatMonthLabel(first) : formatShortDate(first);
}
