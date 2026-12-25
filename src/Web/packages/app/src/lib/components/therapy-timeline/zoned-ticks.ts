import { fromAbsolute, fromDate, toCalendarDateTime } from "@internationalized/date";
import { scaleUtc } from "d3-scale";

export interface AxisTick {
  mills: number;
  /** Whether it opens a day in the axis's zone. */
  midnight: boolean;
}

/**
 * About `count` round times of the clock of `timeZone` in a window. d3 rounds in the browser's zone
 * or in UTC only, so the clock's own readings are rounded as if they were UTC and read back.
 */
export function zonedTicks(
  [from, to]: [number, number],
  timeZone: string,
  count: number
): AxisTick[] {
  const reading = (mills: number) =>
    toCalendarDateTime(fromAbsolute(mills, timeZone)).toDate("UTC");
  const ticks = new Map<number, AxisTick>();
  for (const round of scaleUtc()
    .domain([reading(from), reading(to)])
    .ticks(count)) {
    const mills = toCalendarDateTime(fromDate(round, "UTC")).toDate(timeZone).getTime();
    // Times that a clock change leaves out are read as the first one after it.
    if (mills < from || mills > to || ticks.has(mills)) continue;
    ticks.set(mills, {
      mills,
      midnight: round.getUTCHours() === 0 && round.getUTCMinutes() === 0,
    });
  }
  return [...ticks.values()];
}
