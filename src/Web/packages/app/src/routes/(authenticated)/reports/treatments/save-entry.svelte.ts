import { toast } from "svelte-sonner";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { reportTimeZone } from "#lib/reports/report-day.js";
import { createEntry, updateEntry } from "./data.remote";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

/**
 * Stores a record of the treatment dialog and says how that went. False when it was not stored, so
 * that the page keeps the dialog open.
 */
export async function saveEntry(record: EntryRecord): Promise<boolean> {
  const stored = !!record.data.id;
  try {
    if (stored) await updateEntry(toUpdateEntryInput(record));
    else await createEntry(toCreateEntryInput(record, reportTimeZone()));
  } catch (error) {
    console.error("Save error:", error);
    toast.error(stored ? "Failed to update record" : "Failed to create record");
    return false;
  }
  toast.success(stored ? "Record updated successfully" : "Record created successfully");
  return true;
}
