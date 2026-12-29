import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { uniqueBy } from "#lib/utils/collections.js";
import { TREATMENT_PROXIMITY_MS } from "@nocturne/charts/core";

/** The entries behind the markers within the treatment proximity of `time`, one per entry id. */
export function findNearbyEntries(
  markers: readonly { time: Date; recordId?: string | null }[],
  time: Date,
  findEntry: (recordId: string) => EntryRecord | undefined
): EntryRecord[] {
  const at = time.getTime();
  const entries = markers
    .filter((m) => Math.abs(m.time.getTime() - at) < TREATMENT_PROXIMITY_MS)
    .map((m) => findEntry(m.recordId ?? ""))
    .filter((e) => e !== undefined);
  return uniqueBy(entries, (e) => e.data.id);
}
