import type { TenantReviewThresholds, TimeInRangePercentages } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { bgText, bgValue, formatLocale, formatNumber } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import { hourOfDay, wholePercent, type Change } from "./review-format.js";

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

export type RangeBandKey = "veryHigh" | "high" | "target" | "low" | "veryLow";

/**
 * The value one step of the viewer's unit past a band edge, for the band the edge is outside: 181 after 180, 3.8
 * before 3.9. The step is taken in the viewer's unit, since a step in mg/dL can round to the edge itself in mmol/L.
 */
function pastEdge(mgdl: number, direction: 1 | -1): string {
  const mmol = glucoseUnits.current === "mmol";
  const digits = mmol ? 1 : 0;
  return (bgValue(mgdl) + direction * (mmol ? 0.1 : 1)).toLocaleString(formatLocale(), {
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  });
}

/**
 * Every band of a time in ranges bar, highest first, each with its range in the viewer's unit and its figure:
 * `High, 181–250: 24%`. A band whose edge the review does not give is named without a range.
 */
export function rangeBandLines(
  percentages: TimeInRangePercentages,
  thresholds: TenantReviewThresholds
): { key: RangeBandKey; text: string }[] {
  const { veryLow, low, high, veryHigh } = thresholds;
  const figure = (value: number | undefined) => wholePercent(value ?? 0);
  return [
    {
      key: "veryHigh",
      text:
        veryHigh != null
          ? `Very high, above ${bgText(veryHigh)}: ${figure(percentages.veryHigh)}`
          : `Very high: ${figure(percentages.veryHigh)}`,
    },
    {
      key: "high",
      text:
        high != null && veryHigh != null
          ? `High, ${pastEdge(high, 1)}–${bgText(veryHigh)}: ${figure(percentages.high)}`
          : `High: ${figure(percentages.high)}`,
    },
    {
      key: "target",
      text:
        low != null && high != null
          ? `In range, ${bgText(low)}–${bgText(high)}: ${figure(percentages.target)}`
          : `In range: ${figure(percentages.target)}`,
    },
    {
      key: "low",
      text:
        veryLow != null && low != null
          ? `Low, ${bgText(veryLow)}–${pastEdge(low, -1)}: ${figure(percentages.low)}`
          : `Low: ${figure(percentages.low)}`,
    },
    {
      key: "veryLow",
      text:
        veryLow != null
          ? `Very low, below ${bgText(veryLow)}: ${figure(percentages.veryLow)}`
          : `Very low: ${figure(percentages.veryLow)}`,
    },
  ];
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
  return inline ? `below ${bgText(mgdl)}` : `Below ${bgText(mgdl)}`;
}

/** A glucose threshold as a column names it, in the viewer's unit: "Above 180" or "Above 10.0". */
export function aboveLabel(mgdl: number): string {
  return `Above ${bgText(mgdl)}`;
}
