import { plural } from "./plural.js";

/**
 * A count of minutes, in the largest of days and hours that holds it exactly:
 * "1 minute", "90 minutes", "1 hour", "2 days".
 */
export function minutesText(minutes: number): string {
  if (minutes >= 1440 && minutes % 1440 === 0) return daysText(minutes / 1440);
  if (minutes >= 60 && minutes % 60 === 0) return hoursText(minutes / 60);
  return plural(minutes, ["# minute", "# minutes"]);
}

export function hoursText(hours: number): string {
  return plural(hours, ["# hour", "# hours"]);
}

export function daysText(days: number): string {
  return plural(days, ["# day", "# days"]);
}
