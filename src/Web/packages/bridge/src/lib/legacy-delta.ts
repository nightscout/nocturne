import { isRecord, stringField, type Payload } from "./payload.js";

/**
 * The classic `dataUpdate` delta a Nightscout socket client expects once it has authorized: `{
 * delta: true, sgvs?, mbgs?, cals?, treatments?, devicestatus?, profiles?, food? }`, as upstream's
 * `lib/data/calcdelta.js` builds it. The API broadcasts one storage event per record instead, so
 * the bridge folds those into deltas here.
 *
 * LoopFollow reads a delta only for which keys it holds and refetches those collections over REST,
 * and it polls three times slower once the socket has announced itself (see `connected` in
 * `SocketIOServer`), so every live write has to put its key in a delta. A native V4 event carries
 * no v1 document: it puts its key in the delta with nothing under it ({@link REPLACED_WHOLE}).
 */

/** A v1 collection, which names the room a delta is delivered to. */
export type LegacyFamily = "entries" | "treatments" | "devicestatus" | "profiles" | "food";

export type DeltaKey =
  | "sgvs"
  | "mbgs"
  | "cals"
  | "treatments"
  | "devicestatus"
  | "profiles"
  | "food";

export type StorageEventType = "create" | "update" | "delete";

/**
 * The field the API sets on a storage event whose record is dated past its clock-skew bound
 * (`StorageDocumentEvent.BeyondClockSkew`). The web app's room does not receive such an event;
 * classic and v3 clients receive it without the field.
 */
export const BEYOND_CLOCK_SKEW_FIELD = "beyondClockSkew";

/**
 * The field the API sets on a treatment event that no v3 `/storage` client receives
 * (`StorageDocumentEvent.WithheldFromV3`): AAPS recorded the dose itself and keeps its own record.
 * Every other client receives the event without the field.
 */
export const WITHHELD_FROM_V3_FIELD = "withheldFromV3";

/**
 * The fields of an entry that only the web app reads: the id of its stored record, by which it
 * orders readings of one time, and the unsmoothed value that it draws behind the line. Classic and
 * v3 clients receive the entry without them, as Nightscout has none.
 */
const WEB_APP_ENTRY_FIELDS = ["recordId", "unsmoothedBehindMgdl"];

/** `event` as a classic or v3 client receives it. */
export function compatibleEvent(event: Payload): Payload {
  const { doc } = event;
  if (stringField(event, "colName") !== "entries" || !isRecord(doc)) return event;
  if (!WEB_APP_ENTRY_FIELDS.some((field) => field in doc)) return event;
  const kept = Object.entries(doc).filter(([field]) => !WEB_APP_ENTRY_FIELDS.includes(field));
  return { ...event, doc: Object.fromEntries(kept) };
}

/**
 * Each API broadcast category's v1 collection. A V4 category answers to the same read scope as the
 * v1 collection it is listed with (`RealtimeCategories.GoverningScopes` in the API), so a
 * credential holds both or neither.
 */
const FAMILY_OF_CATEGORY: Record<string, LegacyFamily> = {
  entries: "entries",
  glucose: "entries",
  treatments: "treatments",
  care: "treatments",
  devicestatus: "devicestatus",
  device: "devicestatus",
  profiles: "profiles",
  therapy: "profiles",
  // NIGHTSCOUT-COMPAT: upstream's delta never carries `food`, so its clients see a food change only on
  // their next full load. Its web client merges a `food` delta as it merges treatments, by `_id` and
  // `action`, which is how the bridge sends one.
  food: "food",
};

const V1_COLLECTIONS: Record<string, true> = {
  entries: true,
  treatments: true,
  devicestatus: true,
  profiles: true,
  food: true,
};

export const DEFAULT_KEY: Readonly<Record<LegacyFamily, DeltaKey>> = {
  entries: "sgvs",
  treatments: "treatments",
  devicestatus: "devicestatus",
  profiles: "profiles",
  food: "food",
};

/** The keys whose documents a client merges by `_id`, reading `action` for an update or a removal. */
const MERGED_BY_ID: Partial<Record<DeltaKey, true>> = { treatments: true, food: true };

/**
 * The keys whose documents replace all that upstream's client holds (`lib/client/receiveddata.js`),
 * so none is sent with an empty list, which would clear the client's. A `devicestatus` with nothing
 * under it is null: upstream's client passes over it, LoopFollow reads the collection again for it,
 * and AAPS 3 logs it and drops what follows in that delta, which is nothing. `cals` comes beside
 * readings, and no client reads the collection for it, so it is left out.
 */
const REPLACED_WHOLE: Partial<Record<DeltaKey, true>> = { devicestatus: true, cals: true };

/** The V4 record types a v1 client reads from another collection than their category's. */
const V4_RECORD_KEY: Record<string, DeltaKey> = {
  meterGlucose: "mbgs",
  calibration: "cals",
  bgCheck: "treatments",
  deviceEvent: "treatments",
  stateSpan: "treatments",
};

const ENTRY_TYPE_KEY: Record<string, DeltaKey> = { mbg: "mbgs", cal: "cals" };

/** The v1 collection a broadcast category belongs to, if a classic client reads it. */
export function legacyFamily(category: string): LegacyFamily | undefined {
  return FAMILY_OF_CATEGORY[category];
}

/** The v1 collections a socket granted `categories` receives deltas for. */
export function legacyFamilies(categories: readonly string[]): LegacyFamily[] {
  return [...new Set(categories.flatMap((category) => legacyFamily(category) ?? []))];
}

function millsOf(doc: Payload): number | undefined {
  for (const field of [doc.mills, doc.date]) {
    if (typeof field === "number" && Number.isFinite(field)) return field;
  }
  const parsed = Date.parse(stringField(doc, "created_at") ?? stringField(doc, "dateString") ?? "");
  return Number.isFinite(parsed) ? parsed : undefined;
}

/**
 * A device status with its flattened battery as the `uploader`, as upstream's `dataloader.js`
 * rewrites it.
 */
function loadedUploader(status: Payload): Payload {
  const { uploaderBattery, ...rest } = status;
  return uploaderBattery == null ? status : { ...rest, uploader: { battery: uploaderBattery } };
}

/**
 * A v1 document as upstream's ddata holds it: `mills` on every record, `mgdl` on a reading, one
 * battery on a device status.
 */
function ddataDocument(key: DeltaKey, sent: Payload): Payload {
  const doc = key === "devicestatus" ? loadedUploader(sent) : sent;
  const mills = millsOf(doc);
  const mgdl = key === "sgvs" ? doc.sgv : key === "mbgs" ? doc.mbg : undefined;
  return {
    ...doc,
    ...(mills === undefined ? {} : { mills }),
    ...(mgdl === undefined ? {} : { mgdl }),
  };
}

/** Oldest first, as upstream's ddata keeps every collection. */
function byMills(a: Payload, b: Payload): number {
  return Number(a.mills ?? 0) - Number(b.mills ?? 0);
}

/** v1 documents read from the API, shaped and ordered as upstream's ddata holds them under `key`. */
export function ddataDocuments(key: DeltaKey, docs: readonly unknown[]): Payload[] {
  return docs
    .filter(isRecord)
    .map((doc) => ddataDocument(key, doc))
    .sort(byMills);
}

/** The collections the API's full data lists newest first and upstream's oldest first. */
const NEWEST_FIRST_FROM_API: readonly DeltaKey[] = ["sgvs", "mbgs", "cals", "treatments"];

/**
 * The API's full data with its records ordered as upstream's: a client takes the last reading as
 * the newest. Records of one time are reversed too.
 */
export function oldestFirst(data: Payload): Payload {
  const ordered = { ...data };
  for (const key of NEWEST_FIRST_FROM_API) {
    const records = data[key];
    if (Array.isArray(records)) ordered[key] = records.filter(isRecord).reverse().sort(byMills);
  }
  return ordered;
}

interface DeltaEntry {
  family: LegacyFamily;
  key: DeltaKey;
  /** Absent when the event has nothing a v1 client can merge. */
  doc?: Payload;
}

/** Where a storage event lands in a delta, or null for a category no classic client reads. */
export function deltaEntry(eventType: StorageEventType, event: Payload): DeltaEntry | null {
  const category = stringField(event, "colName") ?? stringField(event, "collection");
  const family = category ? legacyFamily(category) : undefined;
  if (!category || !family) return null;

  if (!V1_COLLECTIONS[category]) {
    return {
      family,
      key: V4_RECORD_KEY[stringField(event, "recordType") ?? ""] ?? DEFAULT_KEY[family],
    };
  }

  const doc = isRecord(event.doc) ? event.doc : undefined;
  const key =
    family === "entries"
      ? (ENTRY_TYPE_KEY[stringField(doc, "type") ?? ""] ?? "sgvs")
      : DEFAULT_KEY[family];

  if (eventType === "delete") {
    // Upstream reports a removal only where its client merges by id.
    const id = stringField(doc, "_id") ?? stringField(event, "identifier");
    return MERGED_BY_ID[key] && id
      ? {
          family,
          key,
          doc: {
            _id: id,
            action: "remove",
            ...(doc && millsOf(doc) !== undefined ? { mills: millsOf(doc) } : {}),
          },
        }
      : { family, key };
  }

  if (!doc) return { family, key };
  const document = ddataDocument(key, doc);
  return {
    family,
    key,
    doc: MERGED_BY_ID[key] && eventType === "update" ? { ...document, action: "update" } : document,
  };
}

const HOUR_MS = 3_600_000;
const DAY_MS = 24 * HOUR_MS;

/** How far back upstream holds each collection (`lib/server/cache.js`). It holds the others whole. */
const HELD_FOR_MS: Partial<Record<DeltaKey, number>> = {
  sgvs: 2 * DAY_MS,
  mbgs: 2 * DAY_MS,
  cals: 2 * DAY_MS,
  devicestatus: DAY_MS,
  treatments: 60 * HOUR_MS,
};

/** The treatments whose latest one upstream holds for longer (`lib/data/dataloader.js`). */
const LATEST_HELD_FOR_MS: Readonly<Record<string, number>> = {
  "Profile Switch": 372 * DAY_MS,
  "Sensor Start": 62 * DAY_MS,
  "Sensor Change": 62 * DAY_MS,
  "Sensor Stop": 62 * DAY_MS,
  "Site Change": 62 * DAY_MS,
  "Insulin Change": 62 * DAY_MS,
  "Pump Battery Change": 62 * DAY_MS,
};

/** Whether a treatment dated `mills` still runs at `now`. */
function stillRuns(treatment: Payload, mills: number, now: number): boolean {
  if (treatment.durationType === "indefinite") return true;
  return typeof treatment.duration === "number" && mills + treatment.duration * 60_000 > now;
}

/**
 * What a delta sent at `now` holds of `doc`: nothing of one older than the data a client holds,
 * since a client takes the last reading of a delta as the newest. The key stays in the delta, and
 * that is what makes LoopFollow read the collection again. An edit is sent whatever its age: the
 * full data on authorize can hold older treatments, and a client passes over an unknown id.
 *
 * NIGHTSCOUT-COMPAT: upstream sends no key for a record outside its data, leaves out a treatment
 * that began before its window and still runs, and holds only the latest of each type in
 * {@link LATEST_HELD_FOR_MS}. The bridge cannot tell which is the latest.
 */
function heldDocument(key: DeltaKey, doc: Payload, now: number): Payload | undefined {
  const heldFor = HELD_FOR_MS[key];
  const mills = millsOf(doc);
  if (doc.action === "update" && MERGED_BY_ID[key]) return doc;
  if (heldFor === undefined || mills === undefined || mills >= now - heldFor) return doc;

  const latestHeldFor = LATEST_HELD_FOR_MS[stringField(doc, "eventType") ?? ""] ?? 0;
  return mills >= now - latestHeldFor || stillRuns(doc, mills, now) ? doc : undefined;
}

/**
 * How long a tenant's storage events of one collection are gathered into one delta. One loop cycle
 * writes several records, and each delta makes a LoopFollow refetch.
 */
export const LEGACY_DELTA_WINDOW_MS = 1_000;

/** What the events of one id come to, in the order they arrived. */
interface FoldedDocument {
  removal?: Payload;
  /** The last content, without an `action`; absent when the last event removed it. */
  doc?: Payload;
  /** Whether a client is to add `doc` rather than replace the one it holds. */
  created: boolean;
}

/** The documents of one delta key: those a client merges by `_id` folded, every other as it came. */
interface PendingDocuments {
  asSent: Payload[];
  byId: Map<string, FoldedDocument>;
  /** Whether an event without a document named the key, which then stays in the delta. */
  named: boolean;
}

interface PendingDelta {
  tenantSlug: string;
  family: LegacyFamily;
  records: Map<DeltaKey, PendingDocuments>;
  timer: ReturnType<typeof setTimeout>;
}

function gather(pending: PendingDocuments, key: DeltaKey, doc: Payload): void {
  const id = MERGED_BY_ID[key] ? stringField(doc, "_id") : undefined;
  if (!id) {
    pending.asSent.push(doc);
    return;
  }

  const { action, ...content } = doc;
  const folded = pending.byId.get(id) ?? { created: false };
  pending.byId.set(id, folded);
  if (action === "remove") {
    folded.removal = doc;
    folded.doc = undefined;
    folded.created = false;
    return;
  }

  // As a client does with an update of a document it no longer holds.
  if (action === "update" && folded.removal && !folded.doc) return;

  folded.doc = action === "update" ? content : doc;
  folded.created ||= action !== "update";
}

/**
 * The documents oldest first, one per id. An id that was removed and sent again has two, and all
 * such removals come first, as a client applies a delta in order.
 */
function deltaDocuments(key: DeltaKey, { asSent, byId }: PendingDocuments): Payload[] {
  const now = Date.now();
  const held = (doc: Payload) => {
    const sent = heldDocument(key, doc, now);
    return sent ? [sent] : [];
  };
  const replaced: Payload[] = [];
  const documents = asSent.flatMap(held);
  for (const { removal, doc, created } of byId.values()) {
    if (removal) (doc ? replaced : documents).push(removal);
    if (doc) documents.push(...held(created ? doc : { ...doc, action: "update" }));
  }
  return [...replaced, ...documents.sort(byMills)];
}

/** Gathers storage events into one classic delta per tenant and v1 collection. */
export class LegacyDeltaBuffer {
  private readonly pending = new Map<string, PendingDelta>();

  constructor(
    private readonly emit: (tenantSlug: string, family: LegacyFamily, delta: Payload) => void,
    private readonly windowMs: number = LEGACY_DELTA_WINDOW_MS
  ) {}

  add(tenantSlug: string, eventType: StorageEventType, event: Payload): void {
    const entry = deltaEntry(eventType, event);
    if (!entry) return;

    const id = `${tenantSlug}\n${entry.family}`;
    let pending = this.pending.get(id);
    if (!pending) {
      const timer = setTimeout(() => this.flush(id), this.windowMs);
      timer.unref();
      pending = { tenantSlug, family: entry.family, records: new Map(), timer };
      this.pending.set(id, pending);
    }

    const records = pending.records.get(entry.key) ?? { asSent: [], byId: new Map(), named: false };
    pending.records.set(entry.key, records);
    if (entry.doc) gather(records, entry.key, entry.doc);
    else records.named = true;
  }

  /** Drops what is gathered without emitting it. */
  clear(): void {
    for (const { timer } of this.pending.values()) clearTimeout(timer);
    this.pending.clear();
  }

  private flush(id: string): void {
    const pending = this.pending.get(id);
    if (!pending) return;
    this.pending.delete(id);

    const delta: Payload = { delta: true };
    for (const [key, records] of pending.records) {
      const documents = deltaDocuments(key, records);
      if (documents.length > 0 || !REPLACED_WHOLE[key]) delta[key] = documents;
      else if (records.named && key === "devicestatus") delta[key] = null;
    }
    if (Object.keys(delta).length === 1) return;
    this.emit(pending.tenantSlug, pending.family, delta);
  }
}
