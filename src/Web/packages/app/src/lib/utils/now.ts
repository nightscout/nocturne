import { timeDay } from "d3-time";

/** The current instant as an ISO 8601 string. */
export function isoNow(): string {
  return new Date().toISOString();
}

/** Midnight at the start of `ms`'s day in the browser's time zone, as epoch milliseconds. */
export function startOfLocalDay(ms: number): number {
  return timeDay.floor(new Date(ms)).getTime();
}
