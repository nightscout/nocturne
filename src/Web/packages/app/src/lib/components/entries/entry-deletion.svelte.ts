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

interface EntryCommands {
  remove: (id: string) => Promise<unknown>;
  restore: (id: string) => Promise<unknown>;
}

/** Each call is written out, as `remote-invalidation-guard.test.ts` reads who calls a command. */
const REMOTES: Record<EntryCategoryId, EntryCommands> = {
  bolus: { remove: (id) => bolus.remove(id), restore: (id) => bolus.restore(id) },
  carbs: { remove: (id) => carbs.remove(id), restore: (id) => carbs.restore(id) },
  bgCheck: { remove: (id) => bgCheck.remove(id), restore: (id) => bgCheck.restore(id) },
  note: { remove: (id) => note.remove(id), restore: (id) => note.restore(id) },
  deviceEvent: { remove: (id) => deviceEvent.remove(id), restore: (id) => deviceEvent.restore(id) },
  basalInjection: {
    remove: (id) => basalInjection.remove(id),
    restore: (id) => basalInjection.restore(id),
  },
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
      // @wc-include
      return "a BG check";
    case "note":
      // @wc-include
      return "a note";
    case "deviceEvent":
      // @wc-include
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

interface Outcome {
  /** The records the calls changed. */
  done: StoredEntry[];
  /** The records that were already as a call would leave them. */
  already: StoredEntry[];
  failed: { record: StoredEntry; reason: unknown }[];
}

async function each(
  records: readonly StoredEntry[],
  act: (record: StoredEntry) => Promise<unknown>
): Promise<Outcome> {
  const settled = await Promise.allSettled(records.map(act));
  const outcome: Outcome = { done: [], already: [], failed: [] };
  settled.forEach((result, i) => {
    if (result.status === "fulfilled") outcome.done.push(records[i]);
    else if (errorStatus(result.reason) === 404) outcome.already.push(records[i]);
    else {
      console.error("Failed to delete or restore an entry:", result.reason);
      outcome.failed.push({ record: records[i], reason: result.reason });
    }
  });
  return outcome;
}

/**
 * What the person is told about failed records, or null when there are none. The first reason can
 * also ask the person to sign in again.
 */
function failureText(
  failed: Outcome["failed"],
  sentence: (names: string) => string
): string | null {
  if (failed.length === 0) return null;
  const [{ reason }] = failed;
  confirmIdentity.askAfterRefusal(reason);
  return describeSubmitError(reason, sentence(formatList(failed.map((f) => phrase(f.record)))));
}

/** Whether a failed call can have reached the server and worked, its answer lost. */
export function mayHaveWorked(reason: unknown): boolean {
  const status = errorStatus(reason);
  return status === undefined || status >= 500;
}

export interface Deletion {
  /** The records these calls deleted. */
  taken: StoredEntry[];
  /** The records that are gone now, whoever deleted them. */
  gone: StoredEntry[];
  /** The ids of the records that this or an earlier attempt may have deleted. */
  unsure: string[];
  /** What the person is told about the failed ones, or null when there are none. */
  error: string | null;
}

/**
 * Deletes records at once. `unsure` is that of the attempts before: a record in it that is gone now
 * went with one of them.
 */
export async function deleteEntries(
  records: readonly StoredEntry[],
  unsure: readonly string[]
): Promise<Deletion> {
  const { done, already, failed } = await each(records, ({ kind, id }) => REMOTES[kind].remove(id));
  const gone = [...done, ...already];
  const lost = failed.filter((f) => mayHaveWorked(f.reason));
  const errors = [
    failureText(
      failed.filter((f) => !mayHaveWorked(f.reason)),
      (names) => `Nocturne did not delete ${names}. Try again.`
    ),
    failureText(lost, (names) => `Nocturne could not confirm that it deleted ${names}. Try again.`),
  ].filter((text) => text !== null);
  return {
    taken: [...done, ...already.filter(({ id }) => unsure.includes(id))],
    gone,
    unsure: [...unsure, ...lost.map((f) => f.record.id)].filter(
      (id) => !gone.some((record) => record.id === id)
    ),
    error: errors.length > 0 ? errors.join(" ") : null,
  };
}

/** What the person is told about records whose kind the viewer cannot write. */
export function lockedText(locked: readonly StoredEntry[]): string {
  const names = formatList(locked.map(phrase));
  return `You do not have permission to change ${names}. Save and Delete do not change this data.`;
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
  const { done, failed } = await each(records, ({ kind, id }) => REMOTES[kind].restore(id));
  if (done.length > 0) onRestored();

  // The app that uploaded a record can have sent it again since, and that one stays.
  const replaced = failed.filter((f) => errorStatus(f.reason) === 409);
  if (replaced.length > 0) {
    const names = formatList(replaced.map((f) => phrase(f.record)));
    toast.error(`Nocturne did not restore ${names}, because newer records exist.`);
  }

  const rest = failed.filter((f) => !replaced.includes(f));
  const error = failureText(rest, (names) => `Nocturne did not restore ${names}. Try again.`);
  if (error) {
    toast.error(error, {
      duration: 10_000,
      action: {
        label: "Try again",
        onClick: () =>
          restore(
            rest.map((f) => f.record),
            onRestored
          ),
      },
    });
  }
  if (failed.length === 0) toast.success("Entry restored");
}
