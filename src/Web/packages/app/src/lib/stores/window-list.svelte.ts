import type { Entry, StorageEvent } from "#lib/websocket/types.js";
import { isRecordDocument } from "#lib/websocket/payloads.js";
import { namedEntry, unseenEntries } from "./entry-identity";
import { DAY_MS, initialReadWindows } from "./initial-reads";
import { answerOf } from "./read-answer";

export type StorageAction = "create" | "update" | "delete";

/** How far before the point the last answer reached a read starts, for rows stored late. */
const READ_MARGIN_MS = 2 * 60_000;

export interface WindowListOptions<T> {
  /** Names the list in the log. */
  name: string;
  /** The most rows the list holds, and the most a read asks for. */
  cap: number;
  /** Answers the newest rows between two ISO times, at most `limit` of them. */
  read(from: string, to: string, limit: number): Promise<T[]>;
  /**
   * The read a list starts from, or starts again from, where it is not {@link read} over the last
   * day. `from` gives the start of the first one.
   */
  firstRead?: {
    from(nowMs: number): string;
    read(from: string): Promise<T[]>;
  };
}

/** `records`, newest first, with no more than `cap` of them. */
export function newestCapped<T extends { mills?: number }>(records: T[], cap: number): T[] {
  return records.sort((a, b) => (b.mills || 0) - (a.mills || 0)).slice(0, cap);
}

/**
 * The newest rows of one kind, kept from reads and live events, and the period those reads cover.
 * Only a read that answered extends the period: a live row proves nothing about the rows before it.
 * The rows held have no unread stretch between them unless {@link failed} says so. A counter orders
 * the reads, since the clock that stamps them can be set back.
 */
export abstract class WindowList<T extends { mills?: number }> {
  rows = $state.raw<T[]>([]);

  /**
   * Whether the list lacks what a read missed: one that failed, or one refused after an earlier
   * read answered. Only a later read that answers clears it. A list refused from the start is not
   * failed, since its reader may never see it.
   */
  failed = $state(false);

  /** Whether the latest read was refused, so asking again soon is of no use. */
  refused = false;

  /** When the latest read that answered was asked for; null until one answers. */
  private coveredTo: number | null = null;
  /** The time of the newest row a read brought. A live row does not move it. */
  private newestRead = 0;
  /** The earliest start among the first reads, which later ones keep until one answers. */
  private firstFrom = Infinity;

  private reads = 0;
  private lastAnswered = 0;
  private lastMissed = 0;

  constructor(protected readonly options: WindowListOptions<T>) {}

  /** The pending rows the known ones lack, by the list's own identity. */
  protected abstract unseen(known: readonly T[], pending: readonly T[]): T[];

  /**
   * Reads what the list may lack up to `nowMs`: the first read, a backfill or the retry of either.
   * The result lands the answer and returns how many missed rows it brought, which is none for a
   * list's first answer, so a caller picks when it lands. A failed read marks the list rather than
   * rejecting.
   */
  read(nowMs: number = Date.now()): Promise<() => number> {
    const nth = ++this.reads;
    const { fromMs, rows } = this.request(nowMs);
    return rows.then((answer) => () => this.land(answer, { nth, fromMs, toMs: nowMs }));
  }

  /** Merges rows that say nothing about the period around them; returns how many were new. */
  add(rows: T[]): number {
    const unseen = this.unseen(this.rows, rows);
    if (unseen.length > 0) {
      this.rows = newestCapped([...this.rows, ...unseen], this.options.cap);
    }
    return unseen.length;
  }

  /** Marks a list no read has answered as failed. */
  failUnread(): void {
    if (this.coveredTo === null) this.failed = true;
  }

  /** The point up to which reads have brought every row: an uploader can store rows late. */
  private get readUpTo(): number {
    return Math.min(this.coveredTo ?? 0, this.newestRead);
  }

  /**
   * Asks from the point the last answer reached, whatever live rows came since, and at most a day
   * back. A list never read, or whose period ended over a day ago, starts with its first read.
   */
  private request(nowMs: number): { fromMs: number; rows: Promise<T[] | "refused" | null> } {
    const { name, cap, firstRead } = this.options;
    const { oneDayAgo, to } = initialReadWindows(nowMs);
    const dayAgoMs = nowMs - DAY_MS;

    if (this.coveredTo === null || this.coveredTo < dayAgoMs) {
      let fromMs = dayAgoMs;
      if (this.coveredTo === null) {
        const firstFrom = Date.parse(firstRead?.from(nowMs) ?? oneDayAgo);
        this.firstFrom = Math.min(this.firstFrom, firstFrom);
        fromMs = Math.max(this.firstFrom, dayAgoMs);
      }
      // eslint-disable-next-line svelte/prefer-svelte-reactivity -- formatted at once, never state
      const from = new Date(fromMs).toISOString();
      const read = firstRead ? firstRead.read(from) : this.options.read(from, to, cap);
      return { fromMs, rows: answerOf<T[] | "refused">(name, read, "refused") };
    }

    // A period that ends ahead of now was stamped before the clock was set back, so it says nothing.
    const startMs = this.coveredTo > nowMs ? dayAgoMs : this.readUpTo - READ_MARGIN_MS;
    const fromMs = Math.max(startMs, dayAgoMs);
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- formatted at once, never state
    const read = this.options.read(new Date(fromMs).toISOString(), to, cap);
    return { fromMs, rows: answerOf<T[] | "refused">(`${name} backfill`, read, "refused") };
  }

  private land(
    answer: T[] | "refused" | null,
    { nth, fromMs, toMs }: { nth: number; fromMs: number; toMs: number }
  ): number {
    if (answer === null || answer === "refused") {
      if (nth < this.lastAnswered || nth < this.lastMissed) return 0;
      this.lastMissed = nth;
      this.refused = answer === "refused";
      this.failed = !this.refused || this.coveredTo !== null;
      return 0;
    }

    // The server answers newest first, so a full page reaches back only to its oldest row.
    const times = answer.map((row) => row.mills ?? 0);
    const full = answer.length >= this.options.cap;
    const reachMs = full ? Math.min(...times) : fromMs;
    const first = this.coveredTo === null;
    const joinMs = full ? this.readUpTo : (this.coveredTo ?? 0);
    if (first || reachMs > joinMs) this.dropBefore(reachMs);

    const added = this.add(answer);
    this.newestRead = Math.max(this.newestRead, ...times);
    if (nth > this.lastAnswered) {
      this.lastAnswered = nth;
      this.coveredTo = toMs;
    }
    if (nth > this.lastMissed) {
      this.failed = false;
      this.refused = false;
    }
    return first ? 0 : added;
  }

  /** Drops the rows on the far side of a stretch no read reached. */
  private dropBefore(ms: number): void {
    const kept = this.rows.filter((row) => (row.mills ?? 0) >= ms);
    if (kept.length < this.rows.length) this.rows = kept;
  }
}

/** A list of native v4 records, which are the same record by `id`. */
export class RecordList<T extends { id?: string; mills?: number }> extends WindowList<T> {
  protected unseen(known: readonly T[], pending: readonly T[]): T[] {
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const ids = new Set(known.map((record) => record.id));
    return pending.filter((record) => !ids.has(record.id));
  }

  /**
   * Applies one native record broadcast and returns whether it changed the rows. A create or update
   * replaces the record by id; one stamped over a day ago is outside the list's window, so it is
   * dropped rather than added. A delete removes by id.
   */
  apply(action: StorageAction, event: Pick<StorageEvent, "doc" | "id">): boolean {
    const doc = action !== "delete" && isRecordDocument<T>(event.doc) ? event.doc : undefined;
    const id = action === "delete" ? event.id : doc?.id;
    if (!id) return false;

    const others = this.rows.filter((record) => record.id !== id);
    if (!doc || (doc.mills ?? 0) < Date.now() - DAY_MS) {
      if (others.length === this.rows.length) return false;
      this.rows = others;
      return true;
    }
    this.rows = newestCapped([doc, ...others], this.options.cap);
    return true;
  }
}

/** The glucose entries, which are the same reading by `_id` or by time and value. */
export class GlucoseList extends WindowList<Entry> {
  protected unseen(known: readonly Entry[], pending: readonly Entry[]): Entry[] {
    return unseenEntries(known, pending);
  }

  /** Adds live creates, given oldest first; the latest leads among readings of one time. */
  addCreated(created: Entry[]): void {
    const additions = this.unseen(this.rows, created);
    if (additions.length === 0) return;
    this.rows = newestCapped([...additions.reverse(), ...this.rows], this.options.cap);
  }

  /** Replaces the entry `doc` names; false when the list holds none. */
  replace(doc: Entry): boolean {
    const index = this.rows.findIndex(namedEntry(doc));
    if (index === -1) return false;
    this.rows = this.rows.with(index, doc);
    return true;
  }

  remove(doc: Entry): void {
    const named = namedEntry(doc);
    this.rows = this.rows.filter((entry) => !named(entry));
  }
}
