import { toast } from "svelte-sonner";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { mayHaveWorked } from "#lib/components/entries/entry-deletion.svelte.js";
import { noteSent } from "#lib/components/entries/entry-update-request.js";
import { reportTimeZone } from "#lib/reports/report-day.js";
import { createEntry, updateEntry } from "./data.remote";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

/**
 * Stores a record of the treatment dialog and says how that went. False when it was not stored, so
 * that the page keeps the dialog open. `opened` is the record the dialog showed first.
 */
export async function saveEntry(record: EntryRecord, opened: EntryRecord): Promise<boolean> {
  const stored = !!record.data.id;
  let forgetSent: (() => void) | undefined;
  try {
    if (stored) {
      const input = toUpdateEntryInput(record, opened);
      forgetSent = noteSent(input.data, opened);
      await updateEntry(input);
    } else await createEntry(toCreateEntryInput(record, reportTimeZone()));
  } catch (error) {
    if (!mayHaveWorked(error)) forgetSent?.();
    console.error("Save error:", error);
    toast.error(stored ? "Failed to update record" : "Failed to create record");
    return false;
  }
  toast.success(stored ? "Record updated successfully" : "Record created successfully");
  return true;
}
