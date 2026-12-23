import { toast } from "svelte-sonner";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
import type { EntryCategoryId, EntryRecord } from "#lib/constants/entry-categories.js";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import { formatList, formatNumber } from "#lib/utils/formatting.js";
import * as bolus from "#lib/api/generated/bolus.generated.remote.js";
import * as carbs from "#lib/api/generated/carbIntakes.generated.remote.js";
import * as bgCheck from "#lib/api/generated/bgChecks.generated.remote.js";
import * as note from "#lib/api/generated/notes.generated.remote.js";
import * as deviceEvent from "#lib/api/generated/deviceEvents.generated.remote.js";
import * as basalInjection from "#lib/api/generated/basalInjections.generated.remote.js";

const REMOTES: Record<EntryCategoryId, Pick<typeof bolus, "remove" | "restore">> = {
  bolus,
  carbs,
  bgCheck,
  note,
  deviceEvent,
  basalInjection,
};

/** One stored record, with the amount that names it when its kind has one. */
export interface StoredEntry {
  kind: EntryCategoryId;
  id: string;
  /** Units of a bolus or an injection, or grams of carbs. */
  amount?: number;
}

/** The amount a record's kind is named by. */
export function amountOf(record: EntryRecord): number | undefined {
  switch (record.kind) {
    case "bolus":
      return record.data.insulin;
    case "carbs":
      return record.data.carbs;
    case "basalInjection":
      return record.data.units;
    default:
      return undefined;
  }
}

/** A record as a part of a sentence: "4 U", "45 g", "a note". */
function phrase({ kind, amount }: StoredEntry): string {
  const value = formatNumber(amount);
  switch (kind) {
    case "bolus":
      return `${value} U`;
    case "carbs":
      return `${value} g`;
    case "basalInjection":
      return `${value} U of long-acting insulin`;
    case "bgCheck":
      return "a BG check";
    case "note":
      return "a note";
    case "deviceEvent":
      return "a device event";
  }
}

/** What the dialog shows in place of a section whose record goes with the next save. */
export function removalText({ kind, amount }: StoredEntry): string {
  const value = formatNumber(amount);
  switch (kind) {
    case "bolus":
      return `Insulin, ${value} U, will be deleted when you save.`;
    case "carbs":
      return `Carbs, ${value} g, will be deleted when you save.`;
    case "basalInjection":
      return `Long-acting injection, ${value} U, will be deleted when you save.`;
    case "bgCheck":
      return "This BG check will be deleted when you save.";
    case "note":
      return "This note will be deleted when you save.";
    case "deviceEvent":
      return "This device event will be deleted when you save.";
  }
}

export interface Outcome {
  /** The records the call changed. */
  done: StoredEntry[];
  /** The records that were already as the call would leave them. */
  already: StoredEntry[];
  failed: StoredEntry[];
  /** What the person is told about the failed ones, or null when there are none. */
  error: string | null;
}

async function each(
  records: readonly StoredEntry[],
  act: (record: StoredEntry) => Promise<unknown>,
  failure: (names: string) => string
): Promise<Outcome> {
  const settled = await Promise.allSettled(records.map(act));
  const outcome: Outcome = { done: [], already: [], failed: [], error: null };
  let reason: unknown;
  settled.forEach((result, i) => {
    if (result.status === "fulfilled") outcome.done.push(records[i]);
    else if (errorStatus(result.reason) === 404) outcome.already.push(records[i]);
    else {
      console.error("Failed to delete or restore an entry:", result.reason);
      reason ??= result.reason;
      outcome.failed.push(records[i]);
    }
  });
  if (outcome.failed.length > 0) {
    outcome.error = describeSubmitError(reason, failure(formatList(outcome.failed.map(phrase))));
    confirmIdentity.askAfterRefusal(reason);
  }
  return outcome;
}

export function deleteEntries(records: readonly StoredEntry[]): Promise<Outcome> {
  return each(
    records,
    ({ kind, id }) => REMOTES[kind].remove(id),
    (names) => `Nocturne did not delete ${names}. Try again.`
  );
}

/**
 * Says what a delete took, with an Undo that restores all of it. Records an Undo could not restore
 * are offered again. `onRestored` runs after each Undo that restored something.
 */
export function offerUndo(taken: readonly StoredEntry[], onRestored: () => void): void {
  const names = formatList(taken.map(phrase));
  toast(`Deleted ${names}`, {
    duration: 10_000,
    action: { label: "Undo", onClick: () => restore(taken, onRestored) },
  });
}

async function restore(records: readonly StoredEntry[], onRestored: () => void): Promise<void> {
  const { done, failed, error } = await each(
    records,
    ({ kind, id }) => REMOTES[kind].restore(id),
    (names) => `Nocturne did not restore ${names}. Try again.`
  );
  if (done.length > 0) onRestored();
  if (error) {
    toast.error(error, {
      duration: 10_000,
      action: { label: "Try again", onClick: () => restore(failed, onRestored) },
    });
  } else {
    toast.success("Entry restored");
  }
}
