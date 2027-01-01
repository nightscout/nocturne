import { canonicalDirection } from "@nocturne/ui/glucose";
import type { Note } from "@nocturne/api-client";
import type { Entry, StorageEvent } from "#lib/websocket/types.js";
import { deepEqual } from "#lib/forms/deep-equal.js";
import { isRecordDocument } from "#lib/websocket/payloads.js";
import { entryReadingIdentity, namedEntry, unseenEntries } from "./entry-identity";
import { DAY_MS, initialReadWindows } from "./initial-reads";
import { answerOf } from "./read-answer";
import { serverTime } from "./server-clock.svelte";

export type StorageAction = "create" | "update" | "delete";

/** How far before the point the last answer reached a read starts, for rows stored late. */
const READ_MARGIN_MS = 2 * 60_000;

export interface WindowListOptions<T> {
  /** Names the list in the log. */
  name: string;
  /** The most rows the list holds, and the most a read asks for. */
  cap: number;
  /**
   * Answers the newest rows between two ISO times, at most `limit` of them, or that the reader may
   * not see any, which is the same as a refusal.
   */
  read(from: string, to: string, limit: number): Promise<T[] | "refused">;
  /**
   * The read a list starts from, or starts again from, where it is not {@link read} over the last
   * day. `from` gives the start of the first one.
   */
  firstRead?: {
    from(nowMs: number): string;
    read(from: string): Promise<T[]>;
  };
}

/** The period a missed read leaves unproven: rows with a time in it may be missing. */
export interface ReadGap {
  readonly fromMs: number;
  /** Infinity while nothing proves that rows arrive again. */
  readonly toMs: number;
}

type RecordId<T> = (row: T) => string | undefined;

/**
 * Sorts `rows` in place as the server does: by time, then by the uuid of the stored record, latest
 * first. The text of a lowercase uuid sorts as PostgreSQL sorts the uuid. When a row has no record
 * id, nothing says where it goes among the rows of its time, so those keep the order given.
 */
export function newestFirst<T extends { mills?: number }>(rows: T[], recordId: RecordId<T>): T[] {
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this sort; nothing renders from it
  const unordered = new Set(rows.filter((row) => !recordId(row)).map((row) => row.mills || 0));
  return rows.sort((a, b) => {
    const mills = b.mills || 0;
    const later = mills - (a.mills || 0);
    if (later !== 0 || unordered.has(mills)) return later;
    const [idA, idB] = [recordId(a) ?? "", recordId(b) ?? ""];
    return idA === idB ? 0 : idA < idB ? 1 : -1;
  });
}

/** `rows` as {@link newestFirst} sorts them, with no more than `cap` of them. */
export function newestCapped<T extends { mills?: number }>(
  rows: T[],
  cap: number,
  recordId: RecordId<T> = () => undefined
): T[] {
  return newestFirst(rows, recordId).slice(0, cap);
}

/** The id of the record behind `entry`, whose own `_id` can be the uploader's. */
export const entryRecordId = (entry: Entry): string | undefined => entry.recordId;

/**
 * The newest rows of one kind, kept from reads and live events, and the period those reads cover.
 * Only a read that answered extends the period: a live row proves nothing about the rows before it.
 * The rows held have no unread stretch between them unless {@link failed} says so. A counter orders
 * the reads, since the clock that stamps them can be set back.
 *
 * For the period it covers, an answer replaces the rows held, so an edit or a delete no event
 * brought shows. What arrived live after the read was asked for is applied again on top, since the
 * answer may have been taken before it.
 */
export abstract class WindowList<T extends { mills?: number }> {
  rows = $state.raw<T[]>([]);

  /**
   * What the list lacks after a read it missed: one that failed, or one refused after an earlier
   * read answered. Only a later read that answers clears it. A list refused from the start has
   * none, since its reader may never see it.
   *
   * It starts at the point reads have brought every row up to. It ends when the latest missed read
   * was asked for, but only while {@link feedArrived} says that live events bring what came after. A
   * refused list has no such end, and after {@link loseFeed} there is none until a read answers.
   */
  gap = $state.raw<ReadGap | null>(null);

  /** Whether the list has a {@link gap}. */
  get failed(): boolean {
    return this.gap !== null;
  }

  /**
   * Whether the latest read was refused. Asking again soon is then of no use, and an empty list
   * does not say that there are no rows.
   */
  refused = $state(false);

  /** When the latest read that answered was asked for; null until one answers. */
  private coveredTo: number | null = null;
  /** The time of the newest row a read brought. A live row does not move it. */
  private newestRead = 0;
  /** The earliest start among the first reads, which later ones keep until one answers. */
  private firstFrom = Infinity;
  /** The start of the period the reads cover without a break. */
  private coveredFrom = Infinity;

  private reads = 0;
  private lastAnswered = 0;
  private lastMissed = 0;
  /** The latest read asked for the whole period that has not answered; 0 when none is owed. */
  private wholeOwed = 0;

  /**
   * Whether the latest answer lacked a row the list held in a part of the period it covers. The row
   * may be deleted, or moved to before the read's start, which only a whole read tells: a caller
   * asks for one at once.
   */
  wholeDue = false;

  /** The latest read asked for before {@link startOver}; null once a later one answered. */
  private startsOverAfter: number | null = null;

  /** When the latest missed read was asked for. */
  private missedMs = 0;
  /** The latest read asked for before the live feed was lost; null once a later one answered. */
  private feedLostAfter: number | null = null;

  private inFlight = 0;
  /** The live changes while a read is in flight, each with the latest read asked before it. */
  private arrived: { after: number; change: (rows: T[]) => T[] }[] = [];

  constructor(protected readonly options: WindowListOptions<T>) {}

  /** The pending rows neither known nor pending already, by the list's own identity. */
  protected abstract unseen(known: readonly T[], pending: readonly T[]): T[];

  /** Finds the row of `rows` that is the one given, by the list's own identity. */
  protected abstract finder(rows: readonly T[]): (row: T) => T | undefined;

  /** The uuid the server orders rows of one time by. */
  protected abstract recordId(row: T): string | undefined;

  /** `rows` in the list's order, within its cap. */
  protected ordered(rows: T[]): T[] {
    return newestCapped(rows, this.options.cap, (row) => this.recordId(row));
  }

  /** Whether the list's read serves rows of this kind, so that its answer can show one is gone. */
  protected serves: (row: T) => boolean = () => true;

  /** Applies a live change, and keeps it for the reads in flight to apply again. */
  protected change(change: (rows: T[]) => T[]): void {
    if (this.inFlight > 0) this.arrived.push({ after: this.reads, change });
    this.rows = change(this.rows);
  }

  /**
   * Reads what the list may lack up to `nowMs`: the first read, a backfill or the retry of either.
   * The result lands the answer and returns how many missed rows it brought, which is none for a
   * list's first answer or one that starts it over, so a caller picks when it lands. A failed read
   * marks the list rather than rejecting, and so does an answer that cannot be merged. `whole`
   * reads the whole period the list covers, for a caller that may have missed the edit or the
   * delete of any row; until such a read answers, every later one is whole.
   */
  read(nowMs: number = Date.now(), whole = false): Promise<() => number> {
    const nth = ++this.reads;
    if (whole) this.wholeOwed = nth;
    this.wholeDue = false;
    const startsOver = this.startsOverAfter !== null;
    const { fromMs, endMs, rows } = this.request(nowMs);
    const startsWhole = fromMs <= Math.max(this.coveredFrom, nowMs - DAY_MS);
    this.inFlight++;
    return rows.then((answer) => () => {
      try {
        if (answer === null || answer === "refused") {
          return this.miss(nth, nowMs, answer === "refused");
        }
        return this.land(answer, {
          nth,
          fromMs,
          toMs: nowMs,
          endMs,
          whole: startsWhole,
          startsOver,
        });
      } catch (error) {
        console.error(`Failed to merge ${this.options.name}:`, error);
        return this.miss(nth, nowMs, false);
      } finally {
        if (--this.inFlight === 0) this.arrived = [];
      }
    });
  }

  /** Merges rows that say nothing about the period around them. */
  add(added: T[]): void {
    this.change((rows) => {
      const unseen = this.unseen(rows, added);
      return unseen.length === 0 ? rows : this.ordered([...rows, ...unseen]);
    });
  }

  /** Marks a list no read has answered as failed. */
  failUnread(): void {
    if (this.coveredTo === null) this.openGap(Date.now());
  }

  private openGap(missedMs: number): void {
    this.missedMs = Math.max(missedMs, this.gap ? this.missedMs : 0);
    this.gap = { fromMs: this.readUpTo, toMs: Infinity };
  }

  /** Ends the gap at the missed read, for a live event that came after it. */
  feedArrived(): void {
    const { gap } = this;
    if (!gap || Number.isFinite(gap.toMs) || this.refused) return;
    if (this.inFlight > 0 || this.feedLostAfter !== null) return;
    this.gap = { ...gap, toMs: this.missedMs };
  }

  /** Takes back the end of the gap while no live event says that the feed still runs. */
  feedSilent(): void {
    if (this.gap && Number.isFinite(this.gap.toMs)) this.gap = { ...this.gap, toMs: Infinity };
  }

  /** The live feed may have missed rows, which only a read asked for from now on can bring. */
  loseFeed(): void {
    this.feedLostAfter = this.reads;
    this.feedSilent();
  }

  /**
   * Any row held may be gone, also one before the period the reads cover, so the next read starts
   * the list again with its first read. Of the rows that read serves, its answer leaves only those
   * it brings, one stamped ahead of the clock included, so that read must have no upper end. The
   * rows held stay until it answers.
   */
  startOver(): void {
    this.startsOverAfter = this.reads;
  }

  /** The point up to which reads have brought every row: an uploader can store rows late. */
  private get readUpTo(): number {
    return Math.min(this.coveredTo ?? 0, this.newestRead);
  }

  /**
   * Asks from the point the last answer reached, whatever live rows came since, or from the start
   * of the covered period while a whole read is owed, and at most a day back. A list never read, or
   * whose period ended over a day ago, starts with its first read, and so does one told to
   * {@link startOver}. `endMs` is the latest time the answer covers.
   */
  private request(nowMs: number): {
    fromMs: number;
    endMs: number;
    rows: Promise<T[] | "refused" | null>;
  } {
    const { name, cap, firstRead } = this.options;
    const { oneDayAgo } = initialReadWindows(nowMs);
    // By the server's clock: a device whose clock is behind would leave out the newest rows.
    const { to } = initialReadWindows(serverTime(nowMs));
    const dayAgoMs = nowMs - DAY_MS;

    const startsOver = this.startsOverAfter !== null;
    if (this.coveredTo === null || this.coveredTo < dayAgoMs || startsOver) {
      let fromMs = dayAgoMs;
      if (this.coveredTo === null) {
        const firstFrom = Date.parse(firstRead?.from(nowMs) ?? oneDayAgo);
        this.firstFrom = Math.min(this.firstFrom, firstFrom);
        fromMs = Math.max(this.firstFrom, dayAgoMs);
      }
      // eslint-disable-next-line svelte/prefer-svelte-reactivity -- formatted at once, never state
      const from = new Date(fromMs).toISOString();
      const read = firstRead ? firstRead.read(from) : this.options.read(from, to, cap);
      return {
        fromMs,
        endMs: firstRead ? Infinity : Date.parse(to),
        rows: answerOf<T[] | "refused">(name, read, "refused"),
      };
    }

    // A period that ends ahead of now was stamped before the clock was set back, so it says nothing.
    let startMs = this.coveredTo > nowMs ? dayAgoMs : this.readUpTo - READ_MARGIN_MS;
    if (this.wholeOwed > 0) startMs = Math.min(startMs, this.coveredFrom);
    const fromMs = Math.max(startMs, dayAgoMs);
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- formatted at once, never state
    const read = this.options.read(new Date(fromMs).toISOString(), to, cap);
    return {
      fromMs,
      endMs: Date.parse(to),
      rows: answerOf<T[] | "refused">(`${name} backfill`, read, "refused"),
    };
  }

  /** Marks the list for a read that brought no answer. It added no rows. */
  private miss(nth: number, askedMs: number, refused: boolean): number {
    if (nth < this.lastAnswered || nth < this.lastMissed) return 0;
    this.lastMissed = nth;
    this.refused = refused;
    if (refused && this.coveredTo === null) this.gap = null;
    else this.openGap(askedMs);
    return 0;
  }

  private land(
    answer: T[],
    {
      nth,
      fromMs,
      toMs,
      endMs,
      whole,
      startsOver,
    }: {
      nth: number;
      fromMs: number;
      toMs: number;
      endMs: number;
      whole: boolean;
      startsOver: boolean;
    }
  ): number {
    // A later read has answered since, for a period that ends later.
    if (nth < this.lastAnswered) return 0;

    // The server answers newest first, so a full page reaches back only to its oldest row.
    const times = answer.map((row) => row.mills ?? 0);
    const full = answer.length >= this.options.cap;
    const reachMs = full ? Math.min(...times) : fromMs;
    const first = this.coveredTo === null;
    const joinMs = full ? this.readUpTo : (this.coveredTo ?? 0);
    const before = this.rows;
    const apart = first || startsOver || reachMs > joinMs;
    if (apart) this.dropBefore(reachMs);

    // Rows a full page's oldest one shares its time with may not have fitted on the page.
    const covers = (row: T) => {
      const mills = row.mills ?? 0;
      return mills <= endMs && (full ? mills > reachMs : mills >= reachMs);
    };
    this.replaceCovered(answer, covers);
    for (const { after, change } of this.arrived) if (after >= nth) this.rows = change(this.rows);
    const wasHeld = this.finder(before);
    const added = this.rows.filter((row) => !wasHeld(row)).length;
    const answered = this.finder(answer);
    const holds = this.finder(this.rows);
    const lost = before.some(
      (row) => this.serves(row) && covers(row) && !answered(row) && !holds(row)
    );

    this.newestRead = Math.max(this.newestRead, ...times);
    this.lastAnswered = nth;
    this.coveredFrom = apart ? reachMs : Math.min(this.coveredFrom, reachMs);
    this.coveredTo = toMs;
    if (whole) {
      if (nth >= this.wholeOwed) this.wholeOwed = 0;
    } else if (lost) {
      this.wholeOwed = Math.max(this.wholeOwed, nth);
      this.wholeDue = true;
    }
    if (this.startsOverAfter !== null && nth > this.startsOverAfter) this.startsOverAfter = null;
    if (this.feedLostAfter !== null && nth > this.feedLostAfter) this.feedLostAfter = null;
    if (nth > this.lastMissed) {
      this.gap = null;
      this.refused = false;
    } else if (this.gap) {
      this.gap = { ...this.gap, fromMs: this.readUpTo };
    }
    return first || startsOver ? 0 : added;
  }

  /**
   * Puts `answer` in place of the rows it holds a version of and of those in the period it covers.
   * A row it holds unchanged stays the same object, and so does the array when every row does.
   */
  private replaceCovered(answer: T[], covers: (row: T) => boolean): void {
    const held = this.finder(this.rows);
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const matched = new Set<T>();
    const answered = this.unseen([], answer).map((row) => {
      const known = held(row);
      if (!known) return row;
      matched.add(known);
      return deepEqual(known, row) ? known : row;
    });
    const kept = this.rows.filter((row) => !matched.has(row) && !(this.serves(row) && covers(row)));
    const rows = this.ordered([...answered, ...kept]);
    if (rows.length !== this.rows.length || rows.some((row, i) => row !== this.rows[i])) {
      this.rows = rows;
    }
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
    return pending.filter((record) => {
      if (ids.has(record.id)) return false;
      ids.add(record.id);
      return true;
    });
  }

  protected finder(rows: readonly T[]): (row: T) => T | undefined {
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const byId = new Map(rows.map((record) => [record.id, record]));
    return (row) => byId.get(row.id);
  }

  protected recordId(row: T): string | undefined {
    return row.id;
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

    const added = doc && (doc.mills ?? 0) >= Date.now() - DAY_MS ? [doc] : [];
    const before = this.rows;
    this.change((rows) => {
      const others = rows.filter((record) => record.id !== id);
      return added.length === 0 && others.length === rows.length
        ? rows
        : this.ordered([...added, ...others]);
    });
    return this.rows !== before;
  }
}

/**
 * The notes. A live event goes to every client of the site and does not name who wrote the note, so
 * an edit keeps the name that a read brought.
 */
export class NoteList extends RecordList<Note> {
  override apply(action: StorageAction, event: Pick<StorageEvent, "doc" | "id">): boolean {
    const doc = event.doc;
    const held = isRecordDocument<Note>(doc) && this.rows.find((note) => note.id === doc.id);
    return super.apply(action, held ? { ...event, doc: { ...doc, author: held.author } } : event);
  }
}

/** Whether a chart draws both entries the same. A read and an event give other fields differently. */
function drawnAlike(a: Entry, b: Entry): boolean {
  return (
    a.mills === b.mills &&
    (a.sgv ?? a.mgdl) === (b.sgv ?? b.mgdl) &&
    canonicalDirection(a.direction) === canonicalDirection(b.direction) &&
    (a.outsideSensorRange ?? null) === (b.outsideSensorRange ?? null) &&
    (a.unsmoothedBehindMgdl ?? null) === (b.unsmoothedBehindMgdl ?? null)
  );
}

/** The glucose entries, which are the same reading by `_id` or by time and value. */
export class GlucoseList extends WindowList<Entry> {
  protected unseen(known: readonly Entry[], pending: readonly Entry[]): Entry[] {
    return unseenEntries(known, pending);
  }

  protected finder(rows: readonly Entry[]): (row: Entry) => Entry | undefined {
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const byId = new Map(rows.map((entry) => [entry._id, entry]));
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const byReading = new Map(rows.map((entry) => [entryReadingIdentity(entry), entry]));
    return (row) =>
      (row._id ? byId.get(row._id) : undefined) ?? byReading.get(entryReadingIdentity(row));
  }

  protected recordId(row: Entry): string | undefined {
    return entryRecordId(row);
  }

  /** The read answers sensor readings only; meter and calibration entries arrive live. */
  protected override serves = (row: Entry): boolean => row.type === "sgv";

  /**
   * Whether the list no longer holds a reading of `before` as it was drawn. One the list dropped
   * for its age or its cap does not count.
   */
  revises(before: readonly Entry[]): boolean {
    if (before === this.rows) return false;
    const holds = this.finder(this.rows);
    const oldest = this.rows.at(-1)?.mills ?? 0;
    return before.some((entry) => {
      if (!this.serves(entry) || (entry.mills ?? 0) < oldest) return false;
      const now = holds(entry);
      return !now || !drawnAlike(entry, now);
    });
  }

  /** Adds live creates, given oldest first; the latest leads where no record id gives an order. */
  addCreated(created: Entry[]): void {
    this.change((rows) => {
      const additions = this.unseen(rows, created);
      return additions.length === 0 ? rows : this.ordered([...additions.reverse(), ...rows]);
    });
  }

  /** Replaces the entry `doc` names; false when the list holds none. */
  replace(doc: Entry): boolean {
    const named = namedEntry(doc);
    const held = this.rows.some(named);
    this.change((rows) => {
      const index = rows.findIndex(named);
      if (index !== -1) return this.ordered(rows.with(index, doc));
      return held ? this.ordered([doc, ...rows]) : rows;
    });
    return held;
  }

  remove(doc: Entry): void {
    const named = namedEntry(doc);
    this.change((rows) => rows.filter((entry) => !named(entry)));
  }
}
