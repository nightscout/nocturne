import type { TimeInRangePercentages } from "@nocturne/api-client";
import { bg, formatNumber, hourLabel } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import { wholePercent, type Change } from "./review-format.js";

/** The change in time in range as a label for a screen reader. */
export function changeLabel(change: Change, periodDays: number): string {
  const days = formatNumber(periodDays);
  if (change.underOne) {
    return change.direction === "up"
      ? `Up less than 1 point from the previous ${days} days`
      : `Down less than 1 point from the previous ${days} days`;
  }
  const amount = plural(change.points, ["# point", "# points"]);
  switch (change.direction) {
    case "up":
      return `Up ${amount} from the previous ${days} days`;
    case "down":
      return `Down ${amount} from the previous ${days} days`;
    default:
      return `No change from the previous ${days} days`;
  }
}

/** The change in time in range as a sentence. */
export function changeSentence(change: Change, periodDays: number): string {
  const days = formatNumber(periodDays);
  if (change.underOne) {
    return change.direction === "up"
      ? `Up less than 1 point from the previous ${days} days.`
      : `Down less than 1 point from the previous ${days} days.`;
  }
  const amount = plural(change.points, ["# point", "# points"]);
  switch (change.direction) {
    case "up":
      return `Up ${amount} from the previous ${days} days.`;
    case "down":
      return `Down ${amount} from the previous ${days} days.`;
    default:
      return `No change from the previous ${days} days.`;
  }
}

/** Every band of a stacked time in ranges bar, for a screen reader, so no range is read by colour alone. */
export function rangesLabel(percentages: TimeInRangePercentages, reliable: boolean): string {
  const bands =
    `Very low ${wholePercent(percentages.veryLow ?? 0)}, low ${wholePercent(percentages.low ?? 0)}, ` +
    `in range ${wholePercent(percentages.target ?? 0)}, high ${wholePercent(percentages.high ?? 0)}, ` +
    `very high ${wholePercent(percentages.veryHigh ?? 0)}`;
  return reliable ? bands : `${bands}. Limited data`;
}

/** An hour of the day on the viewer's clock, as a time axis labels it. */
export function hourOfDay(hour: number): string {
  return hourLabel(new Date(2000, 0, 1, hour));
}

/** The glucose by hour of a review, for a screen reader: the hours its median dips lowest and its 95th percentile peaks. */
export function profileLabel(lowestMedianHour: number | null | undefined, highestHour: number | null | undefined, limited: boolean): string {
  const parts = ["Glucose by hour"];
  if (lowestMedianHour != null) parts.push(`Lowest median at ${hourOfDay(lowestMedianHour)}`);
  if (highestHour != null) parts.push(`Highest 95th percentile at ${hourOfDay(highestHour)}`);
  if (limited) parts.push("Limited data");
  return `${parts.join(". ")}.`;
}

/** A glucose threshold as a column names it, in the viewer's unit: "Below 70" or "Below 3.9"; lower case inside a line. */
export function belowLabel(mgdl: number, inline = false): string {
  return inline ? `below ${bg(mgdl)}` : `Below ${bg(mgdl)}`;
}

/** A glucose threshold as a column names it, in the viewer's unit: "Above 180" or "Above 10.0". */
export function aboveLabel(mgdl: number): string {
  return `Above ${bg(mgdl)}`;
}
