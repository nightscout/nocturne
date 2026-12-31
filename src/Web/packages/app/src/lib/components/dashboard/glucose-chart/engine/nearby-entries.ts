import type { EntryCategoryId } from "#lib/constants/entry-categories.js";
import { uniqueBy } from "#lib/utils/collections.js";
import { TREATMENT_PROXIMITY_MS } from "@nocturne/charts/core";

/** The record behind a marker. */
export interface EntryRef {
  kind: EntryCategoryId;
  id: string;
}

type Marker = { time: Date; recordId?: string | null };

/** The records behind the markers within the treatment proximity of `time`, each once. */
export function findNearbyEntries(
  markers: readonly (readonly [EntryCategoryId, readonly Marker[]])[],
  time: Date
): EntryRef[] {
  const near = (marker: Marker) =>
    Math.abs(marker.time.getTime() - time.getTime()) < TREATMENT_PROXIMITY_MS;
  const refs = markers.flatMap(([kind, ofKind]) =>
    ofKind.filter(near).flatMap(({ recordId }) => (recordId ? [{ kind, id: recordId }] : []))
  );
  return uniqueBy(refs, ({ id }) => id);
}
