import type { V4GlucoseReading, V4SummaryResponse } from "@nocturne/api-client";
import { readServerClock } from "@nocturne/app/stores/server-clock.svelte";
import type { Nocturne } from "./api";

/** Reads the site's summary, and from it the difference between the clocks that `serverTime` uses. */
export async function readSummary(api: Pick<Nocturne, "summary">): Promise<V4SummaryResponse> {
  const asked = Date.now();
  const summary = await api.summary.getSummary(0, false);
  if (summary.serverMills) readServerClock(summary.serverMills, asked);
  return summary;
}

type ReadingWithValue = V4GlucoseReading & { sgv: number; mills: number };

/**
 * The summary's current reading. Undefined when it has no value, which a server from before the
 * summary left such a reading out sends as 0.
 */
export function readingWithValue({ current }: V4SummaryResponse): ReadingWithValue | undefined {
  if (!current?.sgv || current.sgv < 0 || current.mills == null) return undefined;
  return { ...current, sgv: current.sgv, mills: current.mills };
}
