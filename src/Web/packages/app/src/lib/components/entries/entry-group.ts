import { toast } from "svelte-sonner";
import { getEntryByTreatmentId } from "#lib/api/entries.remote.js";
import { fresh } from "#lib/api/fresh-query.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";

export interface EntryGroup {
  entry: EntryRecord;
  /** The other records of its group. */
  correlated: EntryRecord[];
}

/**
 * An entry with the rest of its group, from the store when it holds all of it, else from the
 * server. Null when the server cannot give it, which the person is told: a dialog that lacks a dose
 * of the group would have them record that dose again.
 */
export async function loadEntryGroup(
  store: RealtimeStore,
  entry: EntryRecord | { treatmentId: string }
): Promise<EntryGroup | null> {
  if ("kind" in entry && store.holdsGroupOf(entry)) {
    return { entry, correlated: store.findCorrelatedEntries(entry) };
  }
  const treatmentId = "kind" in entry ? (entry.data.id ?? "") : entry.treatmentId;
  try {
    const found = await fresh(getEntryByTreatmentId({ treatmentId }));
    if (found) return found;
    console.warn(`No entry found for treatmentId: ${treatmentId}`);
  } catch (err) {
    console.error("Failed to load an entry:", err);
  }
  toast.error("Could not load this entry. Try again.");
  return null;
}
