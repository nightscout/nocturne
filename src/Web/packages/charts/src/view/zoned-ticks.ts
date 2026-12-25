import {
  fromAbsolute,
  fromDate,
  toCalendarDate,
  toCalendarDateTime,
} from "@internationalized/date";
import { scaleUtc } from "d3-scale";

export interface AxisTick {
  mills: number;
  /** Whether it opens a day in the axis's zone. */
  midnight: boolean;
}

/** Whether an instant opens a day in `timeZone`; the browser's when absent. */
export function startsDay(at: Date | number, timeZone?: string): boolean {
  if (timeZone === undefined) {
    const local = new Date(at);
    return local.getHours() === 0 && local.getMinutes() === 0;
  }
  const mills = Number(at);
  return toCalendarDate(fromAbsolute(mills, timeZone)).toDate(timeZone).getTime() === mills;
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
  // A day whose 00:00 a clock change leaves out still reads as starting there.
  const reading = (mills: number) => {
    const at = fromAbsolute(mills, timeZone);
    return (startsDay(mills, timeZone) ? toCalendarDate(at) : toCalendarDateTime(at)).toDate("UTC");
  };
  const ticks = new Map<number, AxisTick>();
  for (const round of scaleUtc()
    .domain([reading(from), reading(to)])
    .ticks(count)) {
    const mills = toCalendarDateTime(fromDate(round, "UTC")).toDate(timeZone).getTime();
    // Times that a clock change leaves out are read as the first one after it.
    if (mills < from || mills > to || ticks.has(mills)) continue;
    ticks.set(mills, { mills, midnight: startsDay(mills, timeZone) });
  }
  return [...ticks.values()];
}
