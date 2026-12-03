import { plural } from "./plural.js";

/**
 * A count of minutes, in whole hours when it is a whole number of them: "1
 * minute", "90 minutes", "1 hour".
 */
export function minutesText(minutes: number): string {
  if (minutes >= 60 && minutes % 60 === 0) return hoursText(minutes / 60);
  return plural(minutes, ["# minute", "# minutes"]);
}

export function hoursText(hours: number): string {
  return plural(hours, ["# hour", "# hours"]);
}

export function daysText(days: number): string {
  return plural(days, ["# day", "# days"]);
}
