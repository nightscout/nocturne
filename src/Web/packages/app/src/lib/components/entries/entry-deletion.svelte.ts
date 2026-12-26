import { refreshAll } from "$app/navigation";
import { toast } from "svelte-sonner";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
import type { EntryCategoryId, LogCategoryId, LogRecord } from "#lib/constants/entry-categories.js";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { distinct } from "#lib/utils/collections.js";
import { formatList, formatNumber } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import * as bolus from "#lib/api/generated/bolus.generated.remote.js";
import * as carbs from "#lib/api/generated/carbIntakes.generated.remote.js";
import * as bgCheck from "#lib/api/generated/bgChecks.generated.remote.js";
import * as note from "#lib/api/generated/notes.generated.remote.js";
import * as deviceEvent from "#lib/api/generated/deviceEvents.generated.remote.js";
import * as basalInjection from "#lib/api/generated/basalInjections.generated.remote.js";
import * as tempBasal from "#lib/api/generated/tempBasals.generated.remote.js";
import * as stateSpan from "#lib/api/generated/stateSpans.generated.remote.js";

/** What a person can restore: what the log lists, and the temp basals that an app deleted. */
export type RestorableKind = LogCategoryId | "tempBasal";

interface RestoreAnswer {
  /** The records left deleted, because a newer record holds their place. */
  conflicts?: string[];
  /** The records restored behind another copy, which the lists already showed. */
  hidden?: string[];
}

/** Each call is written out, as `remote-invalidation-guard.test.ts` reads who calls a command. */
const REMOVE: Record<EntryCategoryId, (id: string) => Promise<unknown>> = {
  bolus: (id) => bolus.remove(id),
  carbs: (id) => carbs.remove(id),
  bgCheck: (id) => bgCheck.remove(id),
  note: (id) => note.remove(id),
  deviceEvent: (id) => deviceEvent.remove(id),
  basalInjection: (id) => basalInjection.remove(id),
};

const RESTORE: Record<RestorableKind, (ids: string[]) => Promise<RestoreAnswer>> = {
  bolus: (ids) => bolus.bulkRestore(ids),
  carbs: (ids) => carbs.bulkRestore(ids),
  bgCheck: (ids) => bgCheck.bulkRestore(ids),
  note: (ids) => note.bulkRestore(ids),
  deviceEvent: (ids) => deviceEvent.bulkRestore(ids),
  basalInjection: (ids) => basalInjection.bulkRestore(ids),
  tempBasal: (ids) => tempBasal.bulkRestore(ids),
  override: (ids) => stateSpan.bulkRestoreStateSpans(ids),
  temporaryTarget: (ids) => stateSpan.bulkRestoreStateSpans(ids),
};

/** One record of the log or a temp basal, with the amount that names it when its kind has one. */
export interface LoggedRecord {
  kind: RestorableKind;
  id: string;
  /** Units of a bolus or an injection, or grams of carbs. */
  amount?: number;
}

export interface StoredEntry extends LoggedRecord {
  kind: EntryCategoryId;
}

/** The amount a record's kind is named by. */
export function amountOf(record: LogRecord): number | undefined {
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
function phrase({ kind, amount }: LoggedRecord): string {
  const value = formatNumber(amount);
  switch (kind) {
    case "bolus":
      // @wc-include
      return amount == null ? "a bolus" : `${value} U`;
    case "carbs":
      // @wc-include
      return amount == null ? "a carb entry" : `${value} g`;
    case "basalInjection":
      // @wc-include
      return amount == null ? "a long-acting injection" : `${value} U of long-acting insulin`;
    case "bgCheck":
      // @wc-include
      return "a BG check";
    case "note":
      // @wc-include
      return "a note";
    case "deviceEvent":
      // @wc-include
      return "a device event";
    case "override":
      // @wc-include
      return "an override";
    case "tempBasal":
      // @wc-include
      return "a temp basal";
    case "temporaryTarget":
      // @wc-include
      return "a temporary target";
  }
}

/** The most records a sentence names one by one. */
const NAMED_AT_MOST = 6;

/** The records as a part of a sentence: each by its phrase, or their number when that says more. */
function namesOf(records: readonly LoggedRecord[]): string {
  const phrases = records.map(phrase);
  return records.length > NAMED_AT_MOST || new Set(phrases).size < phrases.length
    ? plural(records.length, ["# entry", "# entries"])
    : formatList(phrases);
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

interface Failure<R extends LoggedRecord> {
  record: R;
  reason: unknown;
}

/**
 * What the person is told about failed records, or null when there are none. The first reason can
 * also ask the person to sign in again.
 */
function failureText(
  failed: readonly Failure<LoggedRecord>[],
  sentence: (names: string) => string
): string | null {
  if (failed.length === 0) return null;
  const [{ reason }] = failed;
  confirmIdentity.askAfterRefusal(reason);
  return describeSubmitError(reason, sentence(namesOf(failed.map((f) => f.record))));
}

/** Whether a failed call can have reached the server and worked, its answer lost. */
export function mayHaveWorked(reason: unknown): boolean {
  const status = errorStatus(reason);
  return status === undefined || status >= 500;
}

export interface Deletion<R extends LoggedRecord = StoredEntry> {
  /** The records these calls deleted. */
  taken: R[];
  /** The records that are gone now, whoever deleted them. */
  gone: R[];
  /** The ids of the records that this or an earlier attempt may have deleted. */
  unsure: string[];
  /** What the person is told about the failed ones, or null when there are none. */
  error: string | null;
}

/**
 * Deletes records at once, one call for each. `unsure` is that of the attempts before: a record in
 * it that is gone now went with one of them.
 */
export async function deleteEntries(
  records: readonly StoredEntry[],
  unsure: readonly string[]
): Promise<Deletion> {
  const settled = await Promise.allSettled(records.map(({ kind, id }) => REMOVE[kind](id)));
  return deletionOf(records, settled, unsure);
}

/** What the answers to the deletes of `records`, in their order, mean. `unsure` is as above. */
export function deletionOf<R extends LoggedRecord>(
  records: readonly R[],
  settled: readonly PromiseSettledResult<unknown>[],
  unsure: readonly string[]
): Deletion<R> {
  const done: R[] = [];
  const already: R[] = [];
  const failed: Failure<R>[] = [];
  settled.forEach((result, i) => {
    if (result.status === "fulfilled") done.push(records[i]);
    else if (errorStatus(result.reason) === 404) already.push(records[i]);
    else {
      console.error("Failed to delete an entry:", result.reason);
      failed.push({ record: records[i], reason: result.reason });
    }
  });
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
 * Brings the page up to date after a write: the remote queries, as SvelteKit does after each form.
 *
 * The `load` results can be dropped: closing a dialog also steps the history back, and SvelteKit
 * discards the page data of a refresh that a history step overtakes.
 */
export async function refreshPage(): Promise<void> {
  try {
    await refreshAll();
  } catch (err) {
    console.error("Failed to refresh the page after a write:", err);
  }
}

/**
 * Says what a delete took, with an Undo that restores all of it. Records an Undo could not restore
 * are offered again. An open dialog makes the page behind it inert, the toasts too, so a dialog
 * calls this once it is closed.
 */
export function offerUndo(
  taken: readonly LoggedRecord[],
  realtimeStore: RealtimeStore | null | undefined
): void {
  const names = namesOf(taken);
  toast(`Deleted ${names}`, {
    duration: 10_000,
    action: { label: "Undo", onClick: () => restore(taken, realtimeStore) },
  });
}

/** Restores records with one call for each kind. A record that is live already counts as restored. */
export async function restore(
  records: readonly LoggedRecord[],
  realtimeStore: RealtimeStore | null | undefined
): Promise<void> {
  // The app that uploaded a record can have sent it again since, and that one stays.
  const replaced: LoggedRecord[] = [];
  const unseen: LoggedRecord[] = [];
  const failed: Failure<LoggedRecord>[] = [];
  const kinds = distinct(records.map((record) => record.kind));
  await Promise.all(
    kinds.map(async (kind) => {
      const ofKind = records.filter((record) => record.kind === kind);
      try {
        const { conflicts = [], hidden = [] } = await RESTORE[kind](
          ofKind.map((record) => record.id)
        );
        replaced.push(...ofKind.filter((record) => conflicts.includes(record.id)));
        unseen.push(...ofKind.filter((record) => hidden.includes(record.id)));
      } catch (reason) {
        console.error("Failed to restore entries:", reason);
        // A newer record that arrives during the call refuses the whole call. The next one names it.
        const told = errorStatus(reason) === 409 ? { status: 409 } : reason;
        failed.push(...ofKind.map((record) => ({ record, reason: told })));
      }
    })
  );

  const restored = records.length - replaced.length - failed.length;
  if (restored > 0 || failed.some((f) => mayHaveWorked(f.reason))) {
    realtimeStore?.noteTreatmentWrite();
    void refreshPage();
  }

  if (replaced.length > 0) {
    const names = namesOf(replaced);
    toast.error(`Nocturne did not restore ${names}, because newer records exist.`);
  }

  if (unseen.length > 0) {
    const names = namesOf(unseen);
    toast.info(
      `Nocturne restored ${names}, but does not show it again. Another copy of the same data already shows.`
    );
  }

  const error = failureText(failed, (names) => `Nocturne did not restore ${names}. Try again.`);
  if (error) {
    toast.error(error, {
      duration: 10_000,
      action: {
        label: "Try again",
        onClick: () =>
          restore(
            failed.map((f) => f.record),
            realtimeStore
          ),
      },
    });
  }
  const shown = restored - unseen.length;
  if (restored === records.length && shown > 0) {
    toast.success(plural(shown, ["Entry restored", "# entries restored"]));
  }
}
