import { formatLocale } from "#lib/utils/formatting.js";

/** A number of minutes as the locale writes it, e.g. "75 min". */
export function minutes(value: number): string {
  return new Intl.NumberFormat(formatLocale(), {
    style: "unit",
    unit: "minute",
    unitDisplay: "short",
    maximumFractionDigits: 0,
  }).format(value);
}

/**
 * A length of time given in minutes: minutes under an hour, else hours to one
 * decimal place, e.g. "2.5 hr".
 */
export function duration(minutesValue: number): string {
  if (minutesValue < 60) return minutes(minutesValue);
  return new Intl.NumberFormat(formatLocale(), {
    style: "unit",
    unit: "hour",
    unitDisplay: "short",
    maximumFractionDigits: 1,
  }).format(minutesValue / 60);
}
