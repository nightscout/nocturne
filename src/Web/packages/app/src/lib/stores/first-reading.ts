import type { Entry, V4GlucoseReading, V4SummaryResponse } from "#lib/api/index.js";

/**
 * What the server said of a reading: its classification, its change and when it stops being
 * current.
 */
export type ServedReading = Pick<V4GlucoseReading, "delta" | "status"> &
  Pick<V4SummaryResponse, "staleAfterMills">;

/** The reading a document is rendered with, in the shape the realtime store holds readings. */
export type FirstReading = Pick<Entry, "type" | "mills" | "sgv" | "direction"> & {
  readonly served: ServedReading;
  /** When the server rendered it, in epoch milliseconds. */
  readonly servedAt: number;
};

export function firstReadingOf(summary: V4SummaryResponse, nowMs: number): FirstReading | null {
  const reading = summary.current;
  if (!reading?.mills || !reading.sgv) return null;
  return {
    type: "sgv",
    mills: reading.mills,
    sgv: reading.sgv,
    direction: reading.direction,
    served: {
      delta: reading.delta,
      status: reading.status,
      staleAfterMills: summary.staleAfterMills,
    },
    servedAt: nowMs,
  };
}
