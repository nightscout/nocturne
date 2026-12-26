import { timeHour } from "d3-time";
import { fromAbsolute } from "@internationalized/date";
import { zonedTicks } from "./zoned-ticks.js";

/**
 * The part of a scale this needs. Written structurally rather than as layerchart's `AnyScale`,
 * which the package does not export from its root, and loosely enough that `AnyScale` is assignable
 * to it: a `ticks` prop is called with the scale, so a narrower parameter would not typecheck.
 */
type TickScale = {
  domain?: () => unknown[];
  range: () => unknown[];
  ticks?: (count?: number) => unknown[];
};

/**
 * About `count` round times of a time axis, on the clock of `timeZone`; the scale's own, which are
 * the browser's, when it is absent.
 */
export function clockTicks(
  scale: Pick<TickScale, "domain" | "ticks">,
  count: number,
  timeZone?: string
): Date[] {
  if (timeZone !== undefined && typeof scale.domain === "function") {
    const [from, to] = scale.domain();
    return zonedTicks([Number(from), Number(to)], timeZone, count).map((t) => new Date(t.mills));
  }
  return (scale.ticks?.(count) ?? []).filter((d): d is Date => d instanceof Date);
}

/**
 * How many ticks a bottom axis has room for, or 0 without a pixel range. `spacing` mirrors Axis's
 * own default for that placement.
 */
export function tickCount(scale: Pick<TickScale, "range">, spacing = 80): number {
  const [start, end] = scale.range();
  if (typeof start !== "number" || typeof end !== "number") return 0;
  return Math.max(2, Math.round(Math.abs(end - start) / spacing));
}

function onTheHour(at: Date, timeZone: string | undefined): boolean {
  if (timeZone === undefined) return +timeHour.floor(at) === +at;
  const { minute, second, millisecond } = fromAbsolute(at.getTime(), timeZone);
  return minute === 0 && second === 0 && millisecond === 0;
}

/**
 * Ticks for an hour-labelled time axis: the clock's own ticks, thinned to the ones that land on an
 * hour.
 *
 * layerchart derives this itself from `format="hour"`, but only for its built-in format names:
 * `filterTicksByFormat` hands a custom formatter's ticks back untouched, so an hour label would
 * repeat on every sub-hour tick.
 *
 * Assumes a local-time scale, matching the chart's `scaleTime()`; a `scaleUtc()` would need
 * `utcHour`, whose UTC-midnight ticks local intervals never floor to.
 */
export function hourTicks(scale: TickScale, timeZone?: string): Date[] {
  const count = tickCount(scale);
  if (typeof scale.ticks !== "function" || count === 0) return [];
  return clockTicks(scale, count, timeZone).filter((at) => onTheHour(at, timeZone));
}
