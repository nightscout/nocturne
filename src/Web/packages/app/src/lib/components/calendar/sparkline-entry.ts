import type { PunchCardEntry } from "#lib/api/index.js";

/** A reading of a glucose sparkline. */
export interface SparklineEntry {
  mills: number;
  mgdl: number;
  /** Readings are missing before this one, so the trace starts here. */
  startsRun?: boolean;
}

/** The readings of a punch-card day, as the sparkline draws them. */
export function sparklineEntries(entries: readonly PunchCardEntry[] | undefined): SparklineEntry[] {
  return (entries ?? []).flatMap(({ mills, mgdl, startsRun }) =>
    mills != null && mgdl != null ? [{ mills, mgdl, startsRun }] : []
  );
}
