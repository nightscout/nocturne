import { TrendBucketSize, TrendPeriod } from "#lib/api/index.js";
import { enumValue } from "#lib/components/ui/enum-value.js";

/** What the Trends report shows, in the names the API asks for it by. */
export interface TrendChoice {
  period: TrendPeriod;
  bucketSize: TrendBucketSize;
}

/** Whether a bar for each day of the period would be too thin to read; the API refuses it. */
export function tooLongForDays(period: TrendPeriod): boolean {
  return period === TrendPeriod.SixMonths || period === TrendPeriod.TwelveMonths;
}

/** The choice an address names, with the default for a part it leaves out or that cannot be shown. */
export function resolveTrendChoice(
  period?: string | null,
  bucketSize?: string | null
): TrendChoice {
  const chosen = enumValue(TrendPeriod, period) ?? TrendPeriod.ThreeMonths;
  const size = enumValue(TrendBucketSize, bucketSize) ?? TrendBucketSize.Week;
  return {
    period: chosen,
    bucketSize:
      size === TrendBucketSize.Day && tooLongForDays(chosen) ? TrendBucketSize.Week : size,
  };
}
