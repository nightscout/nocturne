import type { Entry, V4GlucoseReading, V4SummaryResponse } from "#lib/api/index.js";

/**
 * What the server said of a reading: its classification, its change and when it stops being
 * current.
 */
export type ServedReading = Pick<V4GlucoseReading, "delta" | "status"> &
  Pick<V4SummaryResponse, "staleAfterMills">;

/** The reading a document is rendered with, in the shape the realtime store holds readings. */
export type FirstReading = Pick<
  Entry,
  "type" | "mills" | "sgv" | "direction" | "outsideSensorRange"
> & {
  readonly served: ServedReading;
};

/** What tells one reading from another in the store: a corrected reading keeps its time. */
export interface ReadingIdentity {
  readonly mills?: number;
  readonly sgv?: number | null;
  readonly mgdl?: number | null;
  /** The side of the sensor's range the reading was past, as an entry holds it. */
  readonly outsideSensorRange?: string | null;
  /** What the server said of the reading it rendered the document with. */
  readonly served?: ServedReading;
}

/**
 * The reading's time and value as one key, undefined with no reading. The store's entry and the
 * summary's `sgv` both carry the stored mg/dL number unrounded, so they compare exactly.
 */
export function readingKey(reading: ReadingIdentity | null | undefined): string | undefined {
  return reading?.mills ? `${reading.mills}:${reading.sgv ?? reading.mgdl ?? 0}` : undefined;
}

/** The primary CGM's reading, current until `heldUntil` although another CGM can have a newer one. */
export type HeldReading = FirstReading & {
  /** By this device's clock. */
  readonly heldUntil: number;
};

/**
 * The reading the server holds as the current one, null when it holds none. `serverAheadMs` is how
 * far the server's clock is ahead of this device's.
 */
export function heldReadingOf(
  summary: V4SummaryResponse | null | undefined,
  serverAheadMs: number
): HeldReading | null {
  const until = summary?.currentHoldsUntilMills;
  const reading = until ? firstReadingOf(summary) : null;
  return until && reading ? { ...reading, heldUntil: until - serverAheadMs } : null;
}

export function firstReadingOf(summary: V4SummaryResponse): FirstReading | null {
  const reading = summary.current;
  if (!reading?.mills || !reading.sgv) return null;
  return {
    type: "sgv",
    mills: reading.mills,
    sgv: reading.sgv,
    direction: reading.direction,
    outsideSensorRange: reading.outsideSensorRange,
    served: {
      delta: reading.delta,
      status: reading.status,
      staleAfterMills: summary.staleAfterMills,
    },
  };
}
