import type { V4GlucoseReading, V4SummaryResponse } from "@nocturne/api-client";

type ReadingWithValue = V4GlucoseReading & { sgv: number; mills: number };

/**
 * The summary's current reading. Undefined when it has no value, which a server from before the
 * summary left such a reading out sends as 0.
 */
export function readingWithValue({ current }: V4SummaryResponse): ReadingWithValue | undefined {
  if (!current?.sgv || current.sgv < 0 || current.mills == null) return undefined;
  return { ...current, sgv: current.sgv, mills: current.mills };
}
