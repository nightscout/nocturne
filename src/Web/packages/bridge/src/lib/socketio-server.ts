import { Server as SocketIOServerClass, Socket, Namespace, type DefaultEventsMap } from "socket.io";
import { Server as HttpServer, type IncomingMessage } from "http";
import logger from "./logger.js";
import type { ClientInfo, AlarmData, AlarmEvent, OverlayAlarms, ServerStats } from "../types.js";
import {
  verifyHandshakeTicket,
  verifyOverviewTicket,
  isHandshakeTicketShaped,
  normalizeHandshakeHost,
  REALTIME_ADMISSION_PATH,
  HANDSHAKE_TICKET_LIFETIME_MS,
  readRealtimeGrant,
  type RealtimeGrant,
} from "./handshake-ticket.js";
import { isRecord, stringField, type Payload } from "./payload.js";
import { clientAddress, type ForwardedSettings } from "./client-address.js";
import { WaitingConnections } from "./waiting-connections.js";
import {
  BEYOND_CLOCK_SKEW_FIELD,
  DEFAULT_KEY,
  LegacyDeltaBuffer,
  WITHHELD_FROM_V3_FIELD,
  compatibleEvent,
  legacyFamily,
  legacyFamilies,
  ddataDocuments,
  oldestFirst,
  type LegacyFamily,
  type StorageEventType,
} from "./legacy-delta.js";

type EngineConnection = Socket["conn"];

/** What a socket carries from its handshake to its handlers. */
interface BridgeSocketData {
  /** The tenant whose rooms the socket is authorized for. */
  tenantSlug?: string;
  /** The tenant the socket's host resolved to, before it has authorized. */
  pendingTenantSlug?: string;
  /**
   * An access token a legacy client put in its handshake query, which its `authorize` presents when
   * it carries no credential of its own.
   */
  handshakeToken?: string;
  /**
   * Whether the socket's credential may join the tenant-wide room. The room carries live payloads
   * of more than one category, so a guest link that holds single categories stays out of it and
   * joins only its category rooms.
   */
  tenantRelay?: boolean;
  /**
   * The subject whose per-subject room the socket joined, carried from the API admission via the
   * handshake ticket. Absent for a credential that owns no subject, which then receives no
   * per-subject notifications.
   */
  subjectId?: string;
  /** The API broadcast categories whose storage events the socket receives. */
  categories?: string[];
  /** Whether the socket receives the tenant's tracker updates. */
  trackers?: boolean;
  /** Whether the socket receives the tenant's live connector updates. */
  connectors?: boolean;
  /** The kinds of the subject's notifications the socket receives. */
  notificationKinds?: string[];
  /** Whether the socket was admitted through the classic `authorize` exchange. */
  legacy?: boolean;
  loopFollow?: boolean;
  /** What a classic socket's `authorize` acks, from its latest admission. */
  classic?: ClassicPermissions;
  /** Whether the socket has been sent `connected` (see {@link SocketIOServer.announceConnected}). */
  connectedAnnounced?: boolean;
  /** Whether an `/alarm` socket's credential may silence the tenant's alarms. */
  mayAck?: boolean;
  /** Who an `/alarm` socket's acks are relayed for, from its latest admission. */
  ackSubscriber?: AlarmAckSubscriber;
  /** How the socket proves its admission again; absent until it is admitted. */
  readmission?: Readmission;
  /** The pending re-check of the socket's admission. */
  readmissionTimer?: ReturnType<typeof setTimeout>;
  /** When {@link readmissionTimer} runs out, in Unix milliseconds. */
  readmissionDue?: number;
  /** The last v3 subscribe the socket sent, which the next one waits for. */
  lastSubscribe?: Promise<void>;
  /** The last `loadRetro` the socket sent, which the next one waits for. */
  lastRetro?: Promise<void>;
  /** How many `loadRetro` requests the socket sent that are not settled. */
  retrosWaiting?: number;
  /** How many v3 subscribes the socket sent that are not settled. */
  subscribing?: number;
  /** Until when a browser that could not produce a fresh ticket keeps its admission. */
  ticketGraceUntil?: number;
  /** The tenants whose overview rooms an `/overview` socket's ticket names. */
  overviewTenantIds?: string[];
  /** The subject an `/overview` socket was admitted for; a fresh ticket for another is refused. */
  overviewSubjectId?: string;
}

/**
 * A client's own credential, as it presented it. The bridge replays it against the API so the API
 * applies its own policy to the client; the bridge's instance key never stands in for it, which
 * would authenticate any caller as a service.
 */
interface ClientCredential {
  apiSecret?: string;
  token?: string;
  accessToken?: string;
}

/**
 * The permissions upstream's `authorize` acks, which AAPS reads before it writes: `read` to load
 * data, `write` and `write_treatment` to upload. The API decides them from the socket's own
 * credential, and the seam that takes the socket's writes decides them again from that credential.
 */
interface ClassicPermissions {
  read: boolean;
  write: boolean;
  write_treatment: boolean;
}

/** The permissions in an API admission, failing closed: anything absent or malformed is not granted. */
function classicPermissions(admission: unknown): ClassicPermissions {
  return {
    read: isRecord(admission) && admission.read === true,
    write: isRecord(admission) && admission.write === true,
    write_treatment: isRecord(admission) && admission.writeTreatment === true,
  };
}

/** What `authorize` acks to a browser socket, whose ticket carries no classic permissions. */
const TICKET_PERMISSIONS: ClassicPermissions = { read: true, write: false, write_treatment: false };

/** An API admission: the rooms it grants and the permissions a classic socket is acked. */
type Admission = RealtimeGrant & { classic: ClassicPermissions };

/** A credential and the admission the API gave it. */
type Admitted = { credential: ClientCredential; admission: Admission };

/**
 * How an admitted socket proves its admission again, so a credential that is revoked, expires or
 * narrows stops reaching the socket's rooms. A browser holds no credential the bridge can replay,
 * so it is asked for a fresh ticket; every other client's own credential is replayed against the
 * API.
 */
type Readmission =
  | { kind: "ticket" }
  | { kind: "overview" }
  | { kind: "credential"; apiSecret?: string; token?: string }
  | { kind: "storage"; collections: Map<string, StorageSubscription> }
  | AlarmReadmission;

/**
 * One collection a `/storage` socket subscribed to. The socket is in its room while, and only
 * while, the API has granted `accessToken` the collection. `awaiting` is a later token the API has
 * not answered for: it takes over once granted, and until then the socket is held on the one that
 * is proven, so an outage or an unanswerable token keeps no withdrawn room.
 */
interface StorageSubscription {
  accessToken?: string;
  awaiting?: string;
}

/** As {@link StorageSubscription}, for the alarm room. */
interface AlarmReadmission {
  kind: "alarm";
  credential?: ClientCredential;
  awaiting?: ClientCredential[];
}

/**
 * How often a socket admitted on its own credential is re-checked, matching the API's re-check of
 * its hub connections. A ticket socket is re-checked when its ticket expires instead.
 */
export const ADMISSION_RECHECK_INTERVAL_MS = 60_000;

/**
 * How soon a /storage socket's collections whose probe went unanswered are probed again. A
 * collection the API has not yet answered for is neither joined nor refused.
 */
export const UNANSWERED_COLLECTION_RETRY_MS = 10_000;

/** How long a browser has to answer a request for a fresh ticket. */
export const TICKET_REFRESH_TIMEOUT_MS = 10_000;

/** How soon a browser that could not produce a fresh ticket is asked again. */
export const TICKET_RETRY_MS = 30_000;

/** The handshake error for a share host. The web client treats it as final and does not retry. */
export const SHARE_REALTIME_UNSUPPORTED = "share_realtime_unsupported";

/** The handshake error for the wrapped host, whose public pages open no socket. */
export const WRAPPED_REALTIME_UNSUPPORTED = "wrapped_realtime_unsupported";

/** A probe the API did not answer: unreachable, timed out, or failing itself. */
const UNANSWERED = "unanswered";
type Unanswered = typeof UNANSWERED;

/** How far back `loadRetro` reads device status, the window upstream's data loader holds. */
export const RETRO_WINDOW_MS = 24 * 60 * 60 * 1000;

/**
 * The count `loadRetro` asks for: the most a legacy read returns, since upstream returns every
 * device status in its window.
 */
const RETRO_DEVICESTATUS_COUNT = 10_000;

/** How many `loadRetro` requests of one socket may wait: a client sends one for each chart it opens. */
export const MAX_WAITING_RETROS = 20;

/** The writes a classic socket sends, which the API's seam at {@link LEGACY_SOCKET_PATH} answers. */
export const LEGACY_WRITE_EVENTS = ["dbAdd", "dbUpdate", "dbUpdateUnset", "dbRemove"] as const;
type LegacyWriteEvent = (typeof LEGACY_WRITE_EVENTS)[number];

/**
 * Names the bridge on a request it makes with a client's credential. The API does not report a key
 * refused on one to the site's owners (`RefusedKeyReporter.BridgeUserAgent`).
 */
const API_USER_AGENT = "Nocturne-Bridge";

const LEGACY_SOCKET_PATH = "/api/v4/legacy-socket";

/** How long a classic socket's write may take at the API before its ack says it failed. */
const LEGACY_WRITE_TIMEOUT_MS = 30_000;

/** What upstream acks a write it could not process: no stored documents, or its error result. */
const UNPROCESSED_WRITE: Record<LegacyWriteEvent, unknown> = {
  dbAdd: [],
  dbUpdate: { result: "Unable to process update" },
  dbUpdateUnset: { result: "Unable to process update" },
  dbRemove: { result: "Unable to process removal" },
};

type Ack = (result: unknown) => void;

function isAck(callback: unknown): callback is Ack {
  return typeof callback === "function";
}

/**
 * The client's ack, when its last argument is one: Socket.IO passes on whatever a client sent
 * there.
 */
function ackOf(callback: unknown): Ack | undefined {
  return isAck(callback) ? callback : undefined;
}

/**
 * The credential a classic socket's reads and writes carry: the one its `authorize` presented, or
 * none, so a socket that has not authorized, and a ticket socket whose browser credential the
 * bridge does not hold, acts as an anonymous caller.
 */
function classicCredential(socket: BridgeSocket): ClientCredential {
  const { readmission } = socket.data;
  return readmission?.kind === "credential"
    ? { apiSecret: readmission.apiSecret, token: readmission.token }
    : {};
}

/**
 * The API's status as upstream's socket sends it, without the `authorized` block its REST status
 * adds for a token.
 */
function socketStatus(status: Payload): Payload {
  const sent = { ...status };
  delete sent.authorized;
  return sent;
}

/**
 * Whether a probe's status is the API's answer about the credential. A 5xx, 408 or 429 says nothing
 * about it, and re-checking keeps the socket's current admission until the API answers: while it
 * cannot, it broadcasts nothing.
 */
function isAnswer(status: number): boolean {
  return status < 500 && status !== 408 && status !== 429;
}

/** Room a socket joins for one kind of one subject's notifications within a tenant. */
function notificationRoom(tenantSlug: string, subjectId: string, kind: string): string {
  return `tenant:${tenantSlug}:subject:${subjectId}:${kind}`;
}

/** Room a socket joins for one API broadcast category's storage events within a tenant. */
function categoryRoom(tenantSlug: string, category: string): string {
  return `tenant:${tenantSlug}:category:${category}`;
}

/** Room a socket in the tenant-wide room also joins for the tenant's tracker updates. */
function trackerRoom(tenantSlug: string): string {
  return `tenant:${tenantSlug}:trackers`;
}

/** Room a socket in the tenant-wide room also joins for the tenant's live connector updates. */
function connectorRoom(tenantSlug: string): string {
  return `tenant:${tenantSlug}:connectors`;
}

/**
 * Room a classic socket in the tenant-wide room also joins, which keeps the web app's `dataUpdate`
 * from it.
 */
function legacyRoom(tenantSlug: string): string {
  return `tenant:${tenantSlug}:legacy`;
}

/** Room a classic socket joins for one v1 collection's `dataUpdate` deltas within a tenant. */
function legacyFamilyRoom(tenantSlug: string, family: LegacyFamily): string {
  return `tenant:${tenantSlug}:legacy:${family}`;
}

/**
 * The categories a grant's socket receives storage events for. A storage event carries whatever
 * record was just written, backdated or not, so a history-clamped credential receives none and
 * catches up through its own clamped reads.
 */
function storageCategories(grant: RealtimeGrant): string[] {
  return grant.historyClamped ? [] : grant.categories;
}

/**
 * The default-namespace rooms a socket's admission entitles it to. A restricted socket joins only
 * its category rooms, as a guest reaches only its categories through the API hub's `Subscribe`.
 */
function grantedRooms(data: BridgeSocketData): string[] {
  const { tenantSlug, tenantRelay, subjectId, categories = [], notificationKinds = [] } = data;
  if (!tenantSlug) return [];
  const rooms = categories.map((category) => categoryRoom(tenantSlug, category));
  if (data.legacy) {
    rooms.push(...legacyFamilies(categories).map((family) => legacyFamilyRoom(tenantSlug, family)));
  }
  if (tenantRelay !== true) return rooms;
  return [
    `tenant:${tenantSlug}`,
    ...(data.legacy ? [legacyRoom(tenantSlug)] : []),
    ...rooms,
    ...(data.trackers ? [trackerRoom(tenantSlug)] : []),
    ...(data.connectors ? [connectorRoom(tenantSlug)] : []),
    ...(subjectId
      ? notificationKinds.map((kind) => notificationRoom(tenantSlug, subjectId, kind))
      : []),
  ];
}

type BridgeServer = SocketIOServerClass<
  DefaultEventsMap,
  DefaultEventsMap,
  DefaultEventsMap,
  BridgeSocketData
>;
type BridgeNamespace = Namespace<
  DefaultEventsMap,
  DefaultEventsMap,
  DefaultEventsMap,
  BridgeSocketData
>;
type BridgeSocket = Socket<DefaultEventsMap, DefaultEventsMap, DefaultEventsMap, BridgeSocketData>;

/**
 * The collection names the Nightscout v3 `/storage` namespace lets a client subscribe to. Upstream
 * spells the food collection `food`; AndroidAPS sends `foods`, so both are accepted and each socket
 * is answered in its own spelling.
 */
const KNOWN_STORAGE_COLLECTIONS = [
  "devicestatus",
  "entries",
  "profile",
  "treatments",
  "food",
  "foods",
  "settings",
] as const;

type StorageCollection = (typeof KNOWN_STORAGE_COLLECTIONS)[number];

const isStorageCollection = (name: string): name is StorageCollection =>
  KNOWN_STORAGE_COLLECTIONS.some((known) => known === name);

/** Collections a subscribe without a `collections` list receives, as upstream names them. */
const DEFAULT_STORAGE_COLLECTIONS: StorageCollection[] = KNOWN_STORAGE_COLLECTIONS.filter(
  (name) => name !== "foods"
);

/**
 * The API broadcasts storage events under its own collection names (singular `food`, plural
 * `profiles`). Each name maps to every spelling a v3 client may have joined a room under; the first
 * spelling is the family's identity, so two spellings of one collection can be recognised as the
 * same subscription.
 */
const COLLECTION_SPELLINGS: Record<string, string[]> = {
  food: ["food", "foods"],
  foods: ["food", "foods"],
  profiles: ["profile"],
  profile: ["profile"],
};

/** The client spellings a broadcast collection is delivered under. */
function clientCollectionNames(broadcastCollection: string): string[] {
  return COLLECTION_SPELLINGS[broadcastCollection] ?? [broadcastCollection];
}

/** Identity shared by every spelling of one collection. */
function collectionIdentity(collection: string): string {
  return clientCollectionNames(collection)[0];
}

/** Room a `/storage` socket joins for a tenant + collection (client spelling). */
function storageRoom(tenantSlug: string, clientCollection: string): string {
  return `storage:${tenantSlug}:${clientCollection}`;
}

/**
 * The storage collections whose changes the cross-tenant overview reads: readings, the treatments
 * and profiles its insulin and carbs on board come from, and device state. A change to any other
 * (AAPS control `settings`) pings no follower.
 */
const OVERVIEW_COLLECTIONS = new Set([
  "entries",
  "glucose",
  "treatments",
  "care",
  "profiles",
  "therapy",
  "devicestatus",
  "device",
]);

/** Whether a relayed storage event changes something the cross-tenant overview shows. */
export function overviewReads(event: Payload): boolean {
  const collection = stringField(event, "colName") ?? stringField(event, "collection");
  return collection !== undefined && OVERVIEW_COLLECTIONS.has(collection);
}

/** Room an `/overview` socket joins for a tenant it follows. */
function overviewRoom(tenantId: string): string {
  return `overview:${tenantId}`;
}

/**
 * Who the bridge relays an `/alarm` subscriber's ack for: the member and the grant its credential's
 * admission named. Neither, for a credential that names no member and no app, which the API records
 * as a Nightscout client.
 */
export interface AlarmAckSubscriber {
  subjectId?: string;
  grantId?: string;
}

function ackSubscriberOf(grant: RealtimeGrant): AlarmAckSubscriber {
  return { subjectId: grant.subjectId, grantId: grant.grantId };
}

/** How soon a `/storage` socket is re-checked: sooner while the API owes an answer for a collection. */
function storageRecheckDelay(collections: Map<string, StorageSubscription>): number {
  return [...collections.values()].some((subscription) => subscription.awaiting !== undefined)
    ? UNANSWERED_COLLECTION_RETRY_MS
    : ADMISSION_RECHECK_INTERVAL_MS;
}

/**
 * Whether a credential can be sent as the headers that carry it. One that cannot is refused: no
 * request goes out for it, so it would otherwise read as one the API never answers for.
 */
function isSendable({ apiSecret, accessToken }: ClientCredential): boolean {
  try {
    new Headers({ "api-secret": apiSecret ?? "", Authorization: `Bearer ${accessToken ?? ""}` });
    return true;
  } catch {
    return false;
  }
}

const isScalar = (value: unknown) => ["string", "number", "boolean"].includes(typeof value);

/** An argument of an `ack` as text; empty for one that is not a plain value. */
const ackText = (value: unknown): string => (isScalar(value) ? String(value) : "");

/** An argument of an `ack` as a number; 0 for one that is none. */
const ackNumber = (value: unknown): number => (isScalar(value) ? Number(value) || 0 : 0);

/** The tenant a v3-namespace socket subscribes to, on its first subscribe or a later one. */
function subscribingTenant(socket: BridgeSocket): string | undefined {
  return socket.data.tenantSlug ?? socket.data.pendingTenantSlug;
}

/** What a v3 socket is told when it presents no credential, or one the API does not know. */
const BAD_ACCESS_TOKEN = "Missing or bad accessToken";

/**
 * The credentials an `/alarm` subscribe presents, in the order Nightscout tries them: a native
 * client's `accessToken` alone, else a web client's API secret, its JWT, and its secret as an
 * access token.
 */
function alarmCredentials(payload: unknown): ClientCredential[] {
  const accessToken = stringField(payload, "accessToken");
  if (accessToken) return [{ accessToken }];

  const secret = stringField(payload, "secret");
  const jwtToken = stringField(payload, "jwtToken");
  // NIGHTSCOUT-COMPAT: a client without a stored secret may send the text `null`.
  const apiSecret = secret === "null" ? undefined : secret;
  return [
    ...(apiSecret ? [{ apiSecret }] : []),
    ...(jwtToken ? [{ accessToken: jwtToken }] : []),
    ...(apiSecret ? [{ token: apiSecret }] : []),
  ];
}

/**
 * Whether an admission reaches the alarm room, which carries every category and every member's
 * alert state: the API must admit the credential to the tenant relay, not merely let it read
 * entries.
 */
const joinsAlarms = (admission: Admission): boolean => admission.tenantRelay;

/**
 * The longest a client may wait for a tenant's first relay and still count as up to date. The first
 * visit to a tenant starts its relay, which takes a moment and must not make every page read
 * twice.
 */
const FIRST_RELAY_WAIT_MS = 5_000;

/**
 * How long after the bridge first asked what alarms of a tenant sound a client that connects is
 * sent them: a restart of the bridge drops every client, and they come back one by one.
 */
const CLIENTS_RETURN_WITHIN_MS = 10 * 60_000;

/** How many alarm groups and levels an {@link AlarmLog} remembers, more than the API holds. */
const REMEMBERED_ALARMS = 500;

/** How much of a group it keeps, which the caller of the API can make as long as it likes. */
const REMEMBERED_GROUP_LENGTH = 128;

/** How many raises of one group and level it remembers, so that a late answer names a known one. */
const REMEMBERED_RAISES = 5;

/** How often a failed question for the alarms that sound is repeated. */
const ALARM_QUESTION_RETRIES = 5;

/** The v2 alarms the bridge has sent a tenant's clients. */
class AlarmLog {
  /** How many alarms and all-clears went out. */
  alarms = 0;
  clears = 0;
  /** The `raiseId`s sent of each group and level, the one raised longest ago first. */
  private readonly sent = new Map<string, string[]>();
  private clientsReturnUntil: number | undefined;

  /** Records an alarm as sent; false when it was before. One without an id counts as new. */
  send(alarm: AlarmData): boolean {
    const raiseId = stringField(alarm, RAISE_ID_FIELD);
    if (raiseId !== undefined) {
      // The API keeps a long group cut, so the group does not decide whether the raise is known.
      if (this.raisesSent().includes(raiseId)) return false;
      const group = stringField(alarm, "group")?.slice(0, REMEMBERED_GROUP_LENGTH);
      const key = JSON.stringify([alarm.level, group]);
      const raises = this.sent.get(key) ?? [];
      this.sent.delete(key);
      this.sent.set(key, [...raises, raiseId].slice(-REMEMBERED_RAISES));
      for (const oldest of this.sent.keys()) {
        if (this.sent.size <= REMEMBERED_ALARMS) break;
        this.sent.delete(oldest);
      }
    }
    this.alarms++;
    return true;
  }

  /** The API was asked what sounds. */
  asked(): void {
    this.clientsReturnUntil ??= Date.now() + CLIENTS_RETURN_WITHIN_MS;
  }

  /**
   * The ids of the alarms that a client that connects now may have missed. Those sent from now on
   * reach it as they do every client.
   */
  missedByNewClient(): ReadonlySet<string> {
    const clientsReturn = Date.now() < (this.clientsReturnUntil ?? Infinity);
    return new Set(clientsReturn ? this.raisesSent() : []);
  }

  private raisesSent(): string[] {
    return [...this.sent.values()].flat();
  }
}

/** Whether an `/alarm` socket is in the alarm room; a re-check may take it out at any time. */
function holdsAlarms(socket: BridgeSocket): boolean {
  const { readmission } = socket.data;
  return readmission?.kind === "alarm" && readmission.credential !== undefined;
}

const RAISE_ID_FIELD = "raiseId";

/** An alarm as clients hear it, without the id that is the bridge's alone. */
function withoutRaiseId({ [RAISE_ID_FIELD]: _raiseId, ...alarm }: AlarmData): AlarmData {
  return alarm;
}

/** Room a `/alarm` socket joins for a tenant. */
function alarmRoom(tenantSlug: string): string {
  return `alarm:${tenantSlug}`;
}

/**
 * Room a `/alarm` socket that may read treatments also joins, for the announcements written as
 * treatments.
 */
function treatmentAnnouncementRoom(tenantSlug: string): string {
  return `alarm:${tenantSlug}:treatments`;
}

/**
 * Set on a v3 read that covers the last 24 hours only. Must stay in sync with
 * `ServiceNames.Headers.HistoryClamped` on the API.
 */
const HISTORY_CLAMPED_HEADER = "X-Nocturne-History-Clamped";

/**
 * Map each v3-client collection name to the API v3 endpoint path it reads from. The API's
 * controller names don't always match the client collection names (`food` and `foods` →
 * `/api/v3/food`), so this is used to probe per-collection read authorization: a token that can
 * read `/api/v3/entries` is authorized for the `entries` room, but not necessarily for `treatments`
 * or `settings`. `settings` probes the search, so its room needs the API's `settings.admin`: each
 * event carries a whole settings document, AAPS pairing secrets included.
 */
const COLLECTION_READ_ENDPOINT: Record<string, string> = {
  entries: "/api/v3/entries",
  treatments: "/api/v3/treatments",
  devicestatus: "/api/v3/devicestatus",
  profile: "/api/v3/profile",
  food: "/api/v3/food",
  foods: "/api/v3/food",
  settings: "/api/v3/settings",
};

interface SocketIOConfig {
  /** How to read the address a connection came from. */
  forwarded?: ForwardedSettings;
  cors?: {
    origin: string | string[];
    methods?: string[];
    credentials?: boolean;
  };
  transports?: ("websocket" | "polling")[];
  pingTimeout?: number;
  pingInterval?: number;
  /** How long a tenant's storage events of one collection are gathered into one classic delta. */
  legacyDeltaWindowMs?: number;
}

/**
 * Pick the host the connection arrived on: the proxy-forwarded host if present (X-Forwarded-Host),
 * otherwise the Host header. Returns the first value when a header is repeated.
 *
 * Trust model: X-Forwarded-Host is NOT sanitized at the edge — the YARP gateway forwards it as-is
 * and nothing overwrites it, so a client can set it to any value. Safety does not depend on
 * trusting this header. The chosen host is replayed to the API authorization probe together with
 * the client's OWN cookie, and the API applies its per-tenant read policy: a spoofed host only
 * re-points the probe at another tenant, and a private tenant still rejects a non-member cookie, so
 * spoofing can expose only data that is already public. The API resolves tenants from the same
 * header in TenantResolutionMiddleware, so the bridge adds no new trust assumption.
 */
export function pickHandshakeHost(
  headers: Record<string, string | string[] | undefined>
): string | undefined {
  const value = headers["x-forwarded-host"] ?? headers["host"];
  const single = Array.isArray(value) ? value[0] : value;
  return single || undefined;
}

/** Socket.IO query values are `string | string[]`; take the first. */
function queryValue(value: string | string[] | undefined): string | undefined {
  const single = Array.isArray(value) ? value[0] : value;
  return single || undefined;
}

const APEX = Symbol("apex");

/** The subdomain slug a host names, `APEX` for the apex domain, or null for a foreign host. */
function hostTenant(host: string | undefined, baseDomain: string): string | typeof APEX | null {
  if (!host) return null;

  const hostname = host.split(":")[0];
  const baseDomainHost = baseDomain.split(":")[0];

  if (hostname.endsWith(`.${baseDomainHost}`)) {
    const slug = hostname.slice(0, -(baseDomainHost.length + 1));
    return slug || null;
  }

  return hostname === baseDomainHost ? APEX : null;
}

/**
 * Whether a host is a public share link, `<anything>.share.<baseDomain>`. The bare
 * `share.<baseDomain>` is a tenant slug.
 */
export function isShareHost(host: string | undefined, baseDomain: string): boolean {
  const tenant = hostTenant(host, baseDomain);
  return typeof tenant === "string" && /^[^.]+\.share$/i.test(tenant);
}

/**
 * Whether a host is `wrapped.<baseDomain>`, the public year-in-review host. It carries no tenant,
 * and is refused by name so the refusal does not depend on no tenant holding the slug.
 */
export function isWrappedHost(host: string | undefined, baseDomain: string): boolean {
  const tenant = hostTenant(host, baseDomain);
  return typeof tenant === "string" && tenant.toLowerCase() === "wrapped";
}

/**
 * Resolve the tenant slug a host belongs to. A subdomain resolves to its slug; the apex domain
 * resolves to `apexTenantSlug`, the tenant the API serves there (see `discoverApexTenant`). Returns
 * null when the host is foreign or the apex serves no tenant.
 */
export function resolveTenantSlug(
  host: string | undefined,
  baseDomain: string,
  apexTenantSlug: string | null
): string | null {
  const tenant = hostTenant(host, baseDomain);
  return tenant === APEX ? apexTenantSlug : tenant;
}

class SocketIOServer {
  private io: BridgeServer | null = null;
  private httpServer: HttpServer;
  private clients: Map<string, ClientInfo> = new Map();
  private config: SocketIOConfig;
  private readonly waiting = new WaitingConnections();
  private baseDomain: string;
  private apexTenantSlug: string | null;
  private signingSecret: string;
  private apiBaseUrl: string;
  /**
   * Nightscout v3 namespaces for uploaders (AAPS, xDrip+, ...). null until start() attaches them to
   * the same httpServer as the default namespace.
   */
  private storageNsp: BridgeNamespace | null = null;
  private alarmNsp: BridgeNamespace | null = null;
  private overviewNsp: BridgeNamespace | null = null;
  /** The relay each tenant's storage events are reaching the bridge through. */
  private readonly relays = new Map<string, object>();
  /** The relays that were lost and have not come back. */
  private readonly lostRelays = new WeakSet<object>();
  private readonly legacyDeltas: LegacyDeltaBuffer;

  constructor(
    httpServer: HttpServer,
    config: SocketIOConfig = {},
    baseDomain: string,
    apexTenantSlug: string | null = null,
    signingSecret: string = "",
    apiBaseUrl: string = ""
  ) {
    this.httpServer = httpServer;
    this.baseDomain = baseDomain;
    this.apexTenantSlug = apexTenantSlug;
    this.signingSecret = signingSecret;
    this.apiBaseUrl = apiBaseUrl;
    this.legacyDeltas = new LegacyDeltaBuffer((tenantSlug, family, delta) => {
      this.io?.to(legacyFamilyRoom(tenantSlug, family)).emit("dataUpdate", delta);
    }, config.legacyDeltaWindowMs);
    this.config = {
      cors: config.cors ?? { origin: "*", methods: ["GET", "POST"], credentials: true },
      transports: config.transports || ["websocket", "polling"],
      pingTimeout: config.pingTimeout || 60000,
      pingInterval: config.pingInterval || 25000,
      forwarded: config.forwarded ?? {},
    };
  }

  private addressOf(request: IncomingMessage): string | null {
    const forwardedFor = request.headers["x-forwarded-for"];
    return clientAddress(
      Array.isArray(forwardedFor) ? forwardedFor.join(",") : forwardedFor,
      request.socket.remoteAddress ?? null,
      this.config.forwarded ?? {}
    );
  }

  start(): Promise<void> {
    return new Promise((resolve, reject) => {
      try {
        // Create Socket.IO server attached to existing HTTP server
        this.io = new SocketIOServerClass<
          DefaultEventsMap,
          DefaultEventsMap,
          DefaultEventsMap,
          BridgeSocketData
        >(this.httpServer, {
          cors: this.config.cors,
          transports: this.config.transports,
          pingTimeout: this.config.pingTimeout,
          pingInterval: this.config.pingInterval,
          // Legacy Nightscout clients (LoopFollow's socket.io-client-swift) speak
          // Engine.IO v3 and are otherwise rejected with "Unsupported protocol
          // version" before any handler runs.
          allowEIO3: true,
          allowRequest: (request, answer) => {
            const address = this.addressOf(request);
            const room = this.waiting.hasRoom(address);
            if (!room)
              logger.warn(`Refusing a connection from ${address}: too many wait for a sign-in`);
            answer(room ? null : "Too many connections", room);
          },
        });
        this.io.engine.on("connection", (connection: EngineConnection) => {
          this.waiting.add(connection, this.addressOf(connection.request));
          connection.once("close", () => this.waiting.release(connection));
        });

        this.setupHandshakeAuth();
        this.setupEventHandlers();
        this.setupStorageNamespace();
        this.setupAlarmNamespace();
        this.setupOverviewNamespace();

        logger.info("Socket.IO server attached to HTTP server");
        resolve();
      } catch (error) {
        logger.error("Failed to start Socket.IO server:", error);
        reject(error);
      }
    });
  }

  /**
   * Authorize every handshake before it can join a tenant room. The tenant is resolved from the
   * connection's Host, and the connection must present a valid handshake ticket (see
   * handshake-ticket.ts) in its Socket.IO `auth` payload. The web app's `/realtime/ticket` endpoint
   * mints it from the API's realtime admission for the connection, so verifying it here applies the
   * API's policy without a per-connection API call. Unauthorized handshakes are rejected so the
   * socket never receives broadcasts.
   */
  private setupHandshakeAuth(): void {
    if (!this.io) return;
    this.useHandshake(this.io.of("/"), (socket, next) => this.authorizeHandshake(socket, next));
  }

  /**
   * Registers a namespace's handshake middleware behind the share-host and wrapped-host refusals,
   * which run ahead of any tenant resolution, registry read or API probe.
   */
  private useHandshake(
    nsp: BridgeNamespace,
    handshake: (socket: BridgeSocket, next: (err?: Error) => void) => unknown
  ): void {
    nsp.use((socket, next) => {
      const host = pickHandshakeHost(socket.handshake.headers);
      if (isShareHost(host, this.baseDomain)) {
        logger.debug(`Rejecting connection ${socket.id}: share hosts have no realtime`);
        return next(new Error(SHARE_REALTIME_UNSUPPORTED));
      }
      if (isWrappedHost(host, this.baseDomain)) {
        logger.debug(`Rejecting connection ${socket.id}: the wrapped host has no realtime`);
        return next(new Error(WRAPPED_REALTIME_UNSUPPORTED));
      }
      return handshake(socket, next);
    });
  }

  /**
   * Resolve the tenant for a handshake and authorize it from its ticket. Sets
   * `socket.data.tenantSlug` for room assignment on success; calls `next` with an error to reject.
   * Exposed for unit testing.
   */
  async authorizeHandshake(socket: BridgeSocket, next: (err?: Error) => void): Promise<void> {
    try {
      const host = pickHandshakeHost(socket.handshake.headers);
      const tenantSlug = await this.resolveTenant(host);
      if (!tenantSlug) {
        logger.warn(`Rejecting connection ${socket.id}: no resolvable tenant`);
        return next(new Error("tenant_unresolved"));
      }

      // Engine.IO v3 clients have no `auth` payload — that arrived with the v4
      // protocol — so also accept the ticket from the handshake query. A query
      // token that is not shaped as a ticket is a legacy client's access token
      // (LoopFollow sends one there), which its `authorize` presents to the API.
      const queryToken = queryValue(socket.handshake.query?.token);
      const clientToken =
        queryToken && !isHandshakeTicketShaped(queryToken) ? queryToken : undefined;
      const token =
        stringField(socket.handshake.auth, "token") ?? (clientToken ? undefined : queryToken);
      if (token) {
        // A ticket was offered, so this is the browser path: reject it outright if
        // it doesn't verify. Admitting it silently would leave a client whose
        // ticket merely expired connected but receiving nothing, instead of
        // getting connect_error and retrying with a fresh one.
        const ticket = verifyHandshakeTicket(this.signingSecret, token);
        if (!ticket) {
          logger.warn(
            `Rejecting connection ${socket.id}: invalid handshake ticket for tenant ${tenantSlug}`
          );
          return next(new Error("unauthorized"));
        }

        // Bind the ticket to the host the connection actually arrived on, so a
        // ticket minted for one tenant can't be replayed on another tenant's socket.
        if (ticket.h !== normalizeHandshakeHost(host!)) {
          logger.warn(
            `Rejecting connection ${socket.id}: handshake ticket host mismatch for tenant ${tenantSlug}`
          );
          return next(new Error("unauthorized"));
        }

        if (!(await this.isCurrentTenant(tenantSlug, ticket.t))) {
          logger.warn(
            `Rejecting connection ${socket.id}: handshake ticket names a tenant ${tenantSlug} no longer serves`
          );
          return next(new Error("unauthorized"));
        }

        this.setGrant(socket, tenantSlug, ticket);
        if (!this.holdsTenantNow(tenantSlug, ticket.t)) {
          logger.warn(
            `Rejecting connection ${socket.id}: tenant ${tenantSlug} changed while the handshake was admitted`
          );
          this.clearGrant(socket);
          return next(new Error("unauthorized"));
        }
        socket.data.readmission = { kind: "ticket" };
        this.scheduleReadmission(socket, ticket.exp - Date.now());
        return next();
      }

      // No ticket offered at all: admit the socket unauthorized so a legacy
      // Nightscout client can complete the classic `authorize` exchange, which it
      // sends only after connecting. The socket joins no room until that succeeds,
      // so it receives nothing in the meantime.
      logger.debug(
        `Connection ${socket.id} carries no ticket; awaiting classic authorize for tenant ${tenantSlug}`
      );
      socket.data.pendingTenantSlug = tenantSlug;
      socket.data.handshakeToken = clientToken;
      next();
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      logger.error(`Rejecting connection ${socket.id}: authorization error: ${message}`);
      next(new Error("authorization_error"));
    }
  }

  private setupEventHandlers(): void {
    if (!this.io) return;

    this.io.on("connection", (socket: BridgeSocket) => {
      const clientId = socket.id;
      const clientInfo: ClientInfo = {
        id: clientId,
        connectedAt: new Date(),
        address: socket.handshake.address,
        userAgent: socket.handshake.headers["user-agent"],
      };

      this.clients.set(clientId, clientInfo);
      logger.info(`Client connected: ${clientId} from ${clientInfo.address}`);
      logger.debug(`Total connected clients: ${this.clients.size}`);

      this.joinTenantRoom(socket);
      void this.catchUpPage(socket);

      // Classic Nightscout authorization: legacy clients connect first and then
      // send their credentials in an `authorize` message.
      socket.on("authorize", (payload: unknown, callback?: unknown) => {
        void this.handleAuthorize(socket, payload, ackOf(callback));
      });

      socket.on("loadRetro", (_opts: unknown, callback?: unknown) => {
        const waiting = socket.data.retrosWaiting ?? 0;
        if (waiting >= MAX_WAITING_RETROS) {
          ackOf(callback)?.({ result: "Too many requests" });
          return;
        }
        socket.data.retrosWaiting = waiting + 1;
        socket.data.lastRetro = (socket.data.lastRetro ?? Promise.resolve())
          .then(() =>
            socket.connected ? this.handleLoadRetro(socket, ackOf(callback)) : undefined
          )
          .catch((error) => {
            logger.error(`loadRetro from ${socket.id} failed:`, error);
          })
          .finally(() => {
            socket.data.retrosWaiting = (socket.data.retrosWaiting ?? 1) - 1;
          });
      });

      for (const event of LEGACY_WRITE_EVENTS) {
        socket.on(event, (message: unknown, callback?: unknown) => {
          void this.handleLegacyWrite(socket, event, message, ackOf(callback));
        });
      }

      // Handle client disconnection
      socket.on("disconnect", (reason: string) => {
        clearTimeout(socket.data.readmissionTimer);
        this.clients.delete(clientId);
        logger.info(`Client disconnected: ${clientId}, reason: ${reason}`);
        logger.debug(`Total connected clients: ${this.clients.size}`);
      });

      // Send initial connection acknowledgment
      socket.emit("connect_ack", {
        clientId: clientId,
        serverTime: new Date().toISOString(),
        version: "1.0.0",
      });
    });
  }

  /** Join an authorized socket to the rooms its admission grants (see {@link grantedRooms}). */
  private joinTenantRoom(socket: BridgeSocket): void {
    const rooms = grantedRooms(socket.data);
    for (const room of rooms) {
      socket.join(room);
    }
    if (rooms.length > 0)
      logger.info(
        `Client ${socket.id} joined ${rooms.length} rooms of tenant ${socket.data.tenantSlug}`
      );
  }

  /** Records an admission on the socket, for the rooms it joins. */
  private setGrant(socket: BridgeSocket, tenantSlug: string, grant: RealtimeGrant): void {
    this.onTenantAdmitted(tenantSlug);
    socket.data.tenantSlug = tenantSlug;
    socket.data.pendingTenantSlug = undefined;
    socket.data.tenantRelay = grant.tenantRelay;
    socket.data.subjectId = grant.subjectId;
    socket.data.categories = storageCategories(grant);
    socket.data.trackers = grant.trackers;
    socket.data.connectors = grant.connectors;
    socket.data.notificationKinds = grant.notificationKinds;
  }

  private clearGrant(socket: BridgeSocket): void {
    socket.data.tenantSlug = undefined;
    socket.data.tenantRelay = undefined;
    socket.data.subjectId = undefined;
    socket.data.categories = undefined;
    socket.data.trackers = undefined;
    socket.data.connectors = undefined;
    socket.data.notificationKinds = undefined;
  }

  /** Moves an admitted socket onto the rooms of a fresh admission, leaving any it no longer holds. */
  private regrant(socket: BridgeSocket, tenantSlug: string, grant: RealtimeGrant): void {
    const before = grantedRooms(socket.data);
    this.setGrant(socket, tenantSlug, grant);
    const after = new Set(grantedRooms(socket.data));
    for (const room of before) {
      if (!after.has(room)) socket.leave(room);
    }
    for (const room of after) {
      socket.join(room);
    }
  }

  /** Runs for every socket that is admitted, so its connection counts as signed in from here on. */
  private scheduleReadmission(socket: BridgeSocket, delayMs: number): void {
    this.waiting.release(socket.conn);
    clearTimeout(socket.data.readmissionTimer);
    const timer = setTimeout(() => void this.readmit(socket), Math.max(delayMs, 0));
    timer.unref();
    socket.data.readmissionTimer = timer;
    socket.data.readmissionDue = Date.now() + Math.max(delayMs, 0);
  }

  /**
   * Schedules the re-check after a subscribe, which proved only what it named: a re-check due
   * sooner for the rest is not put off, or a client could hold a withdrawn collection by
   * subscribing again.
   */
  private scheduleReadmissionWithin(socket: BridgeSocket, delayMs: number): void {
    const due = socket.data.readmissionDue ?? Infinity;
    this.scheduleReadmission(socket, Math.min(delayMs, due - Date.now()));
  }

  /**
   * Runs a socket's v3 subscribes, or its `authorize` events, one after another, so the order they
   * were sent in decides, not the order they were answered in. One that waited behind a refusal,
   * which closed the socket, is dropped.
   */
  private inTurn(socket: BridgeSocket, subscribe: () => Promise<void>): Promise<void> {
    socket.data.subscribing = (socket.data.subscribing ?? 0) + 1;
    const turn = (socket.data.lastSubscribe ?? Promise.resolve())
      .then(() => (socket.connected === false ? undefined : subscribe()))
      .finally(() => {
        socket.data.subscribing = (socket.data.subscribing ?? 1) - 1;
      });
    socket.data.lastSubscribe = turn.catch(() => {});
    return turn;
  }

  /**
   * Proves an admitted socket's admission again, narrows its rooms to what the fresh admission
   * grants, and closes it when nothing is granted; then schedules the next re-check. Exposed for
   * unit testing.
   */
  async readmit(socket: BridgeSocket): Promise<void> {
    const { readmission } = socket.data;
    if (!socket.connected || !readmission) return;

    let nextMs: number | null;
    try {
      nextMs = await this.readmitOnce(socket, readmission);
    } catch (error) {
      const reason = error instanceof Error ? error.message : String(error);
      logger.warn(`Re-checking ${socket.id} failed: ${reason}`);
      nextMs = ADMISSION_RECHECK_INTERVAL_MS;
    }
    if (nextMs !== null && socket.connected) this.scheduleReadmission(socket, nextMs);
  }

  /** One re-check; resolves to the delay before the next, or null once the socket is closed. */
  private async readmitOnce(
    socket: BridgeSocket,
    readmission: Readmission
  ): Promise<number | null> {
    if (readmission.kind === "overview") return this.readmitOverview(socket);
    const { tenantSlug } = socket.data;
    if (!tenantSlug) return null;

    switch (readmission.kind) {
      case "ticket": {
        const answer = await this.requestFreshTicket(socket, tenantSlug);
        if (answer === "retry" || answer === "refused")
          return this.withoutFreshTicket(socket, answer);
        socket.data.ticketGraceUntil = undefined;
        this.regrant(socket, tenantSlug, answer);
        if (!this.holdsTenantNow(tenantSlug, answer.t)) {
          logger.warn(
            `Client ${socket.id} is bound to tenant ${tenantSlug}, which changed during its re-check; closing its transport`
          );
          this.disconnectSocket(socket);
          return null;
        }
        return answer.exp - Date.now();
      }
      case "credential": {
        const admission = await this.probeRealtimeAdmission(tenantSlug, readmission);
        if (admission === UNANSWERED) return ADMISSION_RECHECK_INTERVAL_MS;
        if (admission === null) {
          logger.warn(
            `Client ${socket.id} lost its admission for tenant ${tenantSlug}; disconnecting`
          );
          socket.disconnect(true);
          return null;
        }
        this.regrant(socket, tenantSlug, admission);
        socket.data.classic = admission.classic;
        if (
          socket.data.connectedAnnounced &&
          legacyFamilies(socket.data.categories ?? []).length === 0
        ) {
          logger.info(
            `Client ${socket.id} no longer receives deltas for tenant ${tenantSlug}; closing its transport`
          );
          this.disconnectSocket(socket);
          return null;
        }
        this.announceConnected(socket);
        return ADMISSION_RECHECK_INTERVAL_MS;
      }
      case "storage": {
        const { collections } = readmission;
        await Promise.all(
          [...collections].map(([collection, subscription]) =>
            this.recheckCollection(socket, tenantSlug, collections, collection, subscription)
          )
        );
        if (collections.size === 0 && !socket.data.subscribing) {
          logger.warn(
            `/storage client ${socket.id} lost every collection for tenant ${tenantSlug}; disconnecting`
          );
          socket.disconnect(true);
          return null;
        }
        return storageRecheckDelay(collections);
      }
      case "alarm": {
        await this.recheckAlarm(socket, tenantSlug, readmission);
        const held = socket.data.readmission === readmission ? readmission : undefined;
        if (held && !held.credential && !held.awaiting && !socket.data.subscribing) {
          logger.warn(
            `/alarm client ${socket.id} lost its admission for tenant ${tenantSlug}; disconnecting`
          );
          socket.disconnect(true);
          return null;
        }
        return held?.awaiting ? UNANSWERED_COLLECTION_RETRY_MS : ADMISSION_RECHECK_INTERVAL_MS;
      }
    }
  }

  /**
   * Re-checks the tokens one collection is held on and waits for. Each answer applies only while
   * the collection still names that token, since a subscribe may land meanwhile.
   */
  private async recheckCollection(
    socket: BridgeSocket,
    tenantSlug: string,
    collections: Map<string, StorageSubscription>,
    collection: string,
    subscription: StorageSubscription
  ): Promise<void> {
    const { accessToken, awaiting } = subscription;
    const probe = (token: string | undefined) =>
      token === undefined
        ? undefined
        : this.probeAccessToken(token, tenantSlug, COLLECTION_READ_ENDPOINT[collection]);
    const [held, waited] = await Promise.all([probe(accessToken), probe(awaiting)]);
    if (collections.get(collection) !== subscription) return;

    if (
      accessToken !== undefined &&
      subscription.accessToken === accessToken &&
      held !== "granted" &&
      held !== UNANSWERED
    ) {
      subscription.accessToken = undefined;
      socket.leave(storageRoom(tenantSlug, collection));
    }
    if (awaiting !== undefined && subscription.awaiting === awaiting && waited !== UNANSWERED) {
      subscription.awaiting = undefined;
      if (waited === "granted") {
        this.holdCollection(socket, tenantSlug, collections, collection, awaiting);
        this.onTenantAdmitted(tenantSlug);
      }
    }
    if (
      subscription.accessToken === undefined &&
      subscription.awaiting === undefined &&
      collections.get(collection) === subscription
    ) {
      collections.delete(collection);
    }
  }

  /**
   * Holds a socket in a collection's room on a token the API granted it, and out of the room of the
   * collection's other spelling.
   */
  private holdCollection(
    socket: BridgeSocket,
    tenantSlug: string,
    collections: Map<string, StorageSubscription>,
    collection: string,
    accessToken: string
  ): void {
    for (const other of [...collections.keys()]) {
      if (other === collection || collectionIdentity(other) !== collectionIdentity(collection))
        continue;
      socket.leave(storageRoom(tenantSlug, other));
      collections.delete(other);
    }
    socket.join(storageRoom(tenantSlug, collection));
    collections.set(collection, { accessToken });
  }

  /** As {@link recheckCollection}, for an `/alarm` socket's credentials. */
  private async recheckAlarm(
    socket: BridgeSocket,
    tenantSlug: string,
    readmission: AlarmReadmission
  ): Promise<void> {
    const { credential, awaiting } = readmission;
    const [held, waited] = await Promise.all([
      credential && this.admitFirst(tenantSlug, [credential], joinsAlarms),
      awaiting && this.admitFirst(tenantSlug, awaiting, joinsAlarms),
    ]);
    if (socket.data.readmission !== readmission) return;

    if (awaiting && readmission.awaiting === awaiting && waited !== UNANSWERED) {
      readmission.awaiting = undefined;
      if (waited) {
        const rejoined = readmission.credential === undefined;
        this.holdAlarms(socket, tenantSlug, waited);
        if (rejoined) void this.replayCurrentAlarm(socket, tenantSlug);
        return;
      }
    }
    if (readmission.credential !== credential) return;
    if (held === null) {
      readmission.credential = undefined;
      socket.leave(alarmRoom(tenantSlug));
      socket.leave(treatmentAnnouncementRoom(tenantSlug));
      socket.data.mayAck = false;
    } else if (held !== undefined && held !== UNANSWERED) {
      this.holdAlarms(socket, tenantSlug, held, readmission.awaiting);
    }
  }

  /** Holds a socket in the alarm room on a credential the API admitted to it. */
  private holdAlarms(
    socket: BridgeSocket,
    tenantSlug: string,
    { credential, admission }: Admitted,
    awaiting?: ClientCredential[]
  ): void {
    socket.join(alarmRoom(tenantSlug));
    this.applyAlarmGrant(socket, tenantSlug, admission);
    const { readmission } = socket.data;
    if (readmission?.kind === "alarm") Object.assign(readmission, { credential, awaiting });
    else socket.data.readmission = { kind: "alarm", credential, awaiting };
  }

  /**
   * What a ticket socket whose browser gave no fresh ticket does next: the delay before it is asked
   * again, or null once its transport is closed.
   */
  private withoutFreshTicket(socket: BridgeSocket, answer: "retry" | "refused"): number | null {
    if (answer === "retry") {
      // A browser that could not reach its ticket endpoint, or a bundle that
      // predates the request and never answers, keeps its admission for one
      // more ticket lifetime: a transient outage does not drop every
      // dashboard, and a socket's admission is still never older than two
      // ticket lifetimes.
      socket.data.ticketGraceUntil ??= Date.now() + HANDSHAKE_TICKET_LIFETIME_MS;
      if (Date.now() < socket.data.ticketGraceUntil) return TICKET_RETRY_MS;
    }
    // Closing the transport sends the browser back through its handshake,
    // whose ticket fetch asks the API afresh and ends a denied session.
    logger.info(`Client ${socket.id} gave no fresh ticket; closing its transport`);
    socket.conn.close();
    return null;
  }

  /**
   * Asks a browser socket for a fresh handshake ticket. Resolves to its token, `refused` for a
   * denial, or `retry` when the browser gave no ticket and no denial, or no answer at all.
   */
  private async askForTicket(
    socket: BridgeSocket
  ): Promise<{ token: string } | "retry" | "refused"> {
    let reply: unknown;
    try {
      reply = await socket.timeout(TICKET_REFRESH_TIMEOUT_MS).emitWithAck("realtime_ticket");
    } catch {
      return "retry";
    }
    const token = stringField(reply, "token");
    if (!token) return isRecord(reply) && reply.denied === true ? "refused" : "retry";
    return { token };
  }

  /** Whether a ticket's host is the host the socket arrived on. */
  private arrivedOn(socket: BridgeSocket, ticketHost: string): boolean {
    const host = pickHandshakeHost(socket.handshake.headers);
    return !!host && ticketHost === normalizeHandshakeHost(host);
  }

  /**
   * Asks a browser socket for a fresh handshake ticket. Resolves to the ticket once it verifies for
   * the host the socket arrived on and the tenant `tenantSlug` serves; otherwise as
   * {@link askForTicket}, with a ticket that does not verify `refused`.
   */
  private async requestFreshTicket(socket: BridgeSocket, tenantSlug: string) {
    const answer = await this.askForTicket(socket);
    if (answer === "retry" || answer === "refused") return answer;

    const ticket = verifyHandshakeTicket(this.signingSecret, answer.token);
    if (!ticket || !this.arrivedOn(socket, ticket.h)) return "refused";
    return (await this.isCurrentTenant(tenantSlug, ticket.t)) ? ticket : "refused";
  }

  /**
   * Handle the classic Nightscout `authorize` message.
   *
   * Legacy clients (LoopFollow, Nightscout watchfaces) don't have — and can't obtain — a handshake
   * ticket, because /realtime/ticket mints one only for a browser session the API admits to
   * realtime. They authenticate the way they do against classic Nightscout instead: an API secret
   * (already SHA-1 hashed by the client) and/or a subject token, in the payload or, for the token,
   * in the handshake query. A client may send its access token as `secret`, so a secret the API
   * refuses is presented again as a token. With no credential at all the admission is asked
   * anonymously.
   *
   * Rather than interpret those credentials here, replay them against the same admission the ticket
   * endpoint asks for. The API applies its own per-tenant policy and decides whether the credential
   * may join the tenant room.
   *
   * The probe carries the client's credential and nothing else — never the bridge's instance key,
   * which would authenticate any anonymous caller as a service and hand them another tenant's
   * data.
   *
   * The ack carries the permissions the API admission gives the credential, and the full
   * `dataUpdate` is sent only when they include `read`, as upstream sends it. A refused credential
   * is disconnected with no ack, as upstream disconnects on a failed resolve.
   */
  handleAuthorize(socket: BridgeSocket, payload: unknown, callback?: Ack): Promise<void> {
    return this.inTurn(socket, () => this.authorize(socket, payload, callback));
  }

  private async authorize(socket: BridgeSocket, payload: unknown, callback?: Ack): Promise<void> {
    const deny = (reason: string) => {
      logger.warn(`Authorize failed for ${socket.id}: ${reason}`);
      socket.disconnect(true);
    };

    // Already authorized, by a handshake ticket or an earlier `authorize`: nothing more to do.
    if (socket.data.tenantSlug) {
      callback?.(socket.data.classic ?? TICKET_PERMISSIONS);
      return;
    }

    const tenantSlug = socket.data.pendingTenantSlug;
    if (!tenantSlug) return deny("no resolvable tenant");

    if (!this.apiBaseUrl) return deny("bridge has no API base URL configured");

    const secret = stringField(payload, "secret");
    const admitted = await this.admitFirst(tenantSlug, [
      { apiSecret: secret, token: stringField(payload, "token") ?? socket.data.handshakeToken },
      ...(secret ? [{ token: secret }] : []),
    ]);
    if (admitted === null || admitted === UNANSWERED) return deny("API denied the credential");
    const { credential, admission } = admitted;

    this.setGrant(socket, tenantSlug, admission);
    socket.data.legacy = true;
    socket.data.loopFollow = stringField(payload, "client") === "LoopFollow";
    socket.data.classic = admission.classic;
    socket.data.handshakeToken = undefined;
    this.joinTenantRoom(socket);
    socket.data.readmission = { kind: "credential", ...credential };
    this.scheduleReadmission(socket, ADMISSION_RECHECK_INTERVAL_MS);
    logger.info(`Client ${socket.id} authorized via legacy credentials for tenant: ${tenantSlug}`);
    this.announceConnected(socket);
    if (admission.classic.read) {
      await this.sendFullDataUpdate(
        socket,
        tenantSlug,
        credential,
        isRecord(payload) && Boolean(payload.status)
      );
    }
    callback?.(admission.classic);
  }

  /**
   * Sends a classic socket that has just authorized the full, non-delta `dataUpdate` upstream sends
   * then: its `dataWithRecentStatuses`, which the API serves as `/api/v2/ddata`, with `status` when
   * the client asked for it. Read with the socket's own credential, so the API's read policy and
   * history clamp apply. Nothing is sent when the API does not serve it, as upstream sends nothing
   * before its first load; a status it cannot read is left out.
   */
  private async sendFullDataUpdate(
    socket: BridgeSocket,
    tenantSlug: string,
    credential: ClientCredential,
    withStatus: boolean
  ): Promise<void> {
    const served = await this.readAsClient(tenantSlug, credential, "/api/v2/ddata");
    if (!isRecord(served)) return;
    const data = oldestFirst(served);
    if (withStatus) {
      const status = await this.readAsClient(tenantSlug, credential, "/api/v1/status");
      if (isRecord(status)) data.status = socketStatus(status);
    }
    if (socket.connected) socket.emit("dataUpdate", data);
  }

  /**
   * Handles the classic `loadRetro` request: acks `{ result: 'success' }` and sends the socket a
   * `retroUpdate` carrying the last {@link RETRO_WINDOW_MS} of device status, oldest first, or acks
   * `{ result: 'Not permitted' }` when its credential may not read device status. A socket that has
   * not authorized reads as an anonymous caller, as upstream resolves its default permissions; so
   * does a ticket socket, since the bridge holds no credential of a browser's to replay. The read
   * uses the socket's own credential, so the API's history clamp narrows it. When the API gives no
   * answer the `retroUpdate` carries no device status, as upstream's does before its first load.
   * Exposed for unit testing.
   */
  async handleLoadRetro(socket: BridgeSocket, callback?: Ack): Promise<void> {
    const tenantSlug = socket.data.tenantSlug ?? socket.data.pendingTenantSlug;
    const credential = classicCredential(socket);

    const devicestatus =
      tenantSlug && this.apiBaseUrl
        ? await this.readAsClient(tenantSlug, credential, "/api/v1/devicestatus", {
            "find[created_at][$gte]": new Date(Date.now() - RETRO_WINDOW_MS).toISOString(),
            count: String(RETRO_DEVICESTATUS_COUNT),
          })
        : null;
    if (devicestatus === null) {
      logger.debug(`loadRetro from ${socket.id} not permitted`);
      callback?.({ result: "Not permitted" });
      return;
    }

    callback?.({ result: "success" });
    socket.emit(
      "retroUpdate",
      Array.isArray(devicestatus)
        ? { devicestatus: ddataDocuments("devicestatus", devicestatus) }
        : {}
    );
  }

  /**
   * Handles a classic socket's `dbAdd`, `dbUpdate`, `dbUpdateUnset` or `dbRemove`: forwards the
   * message to the API's seam, which checks and applies it as upstream does, and acks the seam's
   * answer. The write carries the socket's own credential and nothing else (see
   * {@link classicCredential}), so it can do no more than that credential can. A socket that has not
   * authorized is forwarded too, since upstream answers a malformed message before it asks; the
   * seam refuses it the write. When the API gives no answer the ack is the one upstream sends for a
   * write it could not process. Exposed for unit testing.
   */
  async handleLegacyWrite(
    socket: BridgeSocket,
    event: LegacyWriteEvent,
    message: unknown,
    callback?: Ack
  ): Promise<void> {
    const tenantSlug = socket.data.tenantSlug ?? socket.data.pendingTenantSlug;
    let answer: unknown = UNPROCESSED_WRITE[event];
    if (tenantSlug && this.apiBaseUrl) {
      try {
        const response = await this.fetchAsClient(
          tenantSlug,
          classicCredential(socket),
          LEGACY_SOCKET_PATH,
          {},
          {
            body: {
              event,
              message: message ?? null,
              authorized: socket.data.tenantSlug !== undefined,
            },
            timeoutMs: LEGACY_WRITE_TIMEOUT_MS,
          }
        );
        if (response.ok) answer = await response.json();
        else logger.warn(`Classic ${event} from ${socket.id} was answered ${response.status}`);
      } catch (error) {
        const reason = error instanceof Error ? error.message : String(error);
        logger.warn(`Classic ${event} from ${socket.id} failed: ${reason}`);
      }
    }
    callback?.(answer);
  }

  /**
   * Reads `path` from the API as the client, scoped to the connection's tenant. Resolves to the
   * parsed body, null when the API refused the credential, or `unanswered` when it gave no answer.
   */
  private async readAsClient(
    tenantSlug: string,
    credential: ClientCredential,
    path: string,
    query: Record<string, string> = {}
  ): Promise<unknown> {
    if (!isSendable(credential)) return null;
    try {
      const response = await this.fetchAsClient(tenantSlug, credential, path, query);
      if (!response.ok) return isAnswer(response.status) ? null : UNANSWERED;
      return await response.json();
    } catch (error) {
      const reason = error instanceof Error ? error.message : String(error);
      logger.warn(`Reading ${path} as a client failed: ${reason}`);
      return UNANSWERED;
    }
  }

  /**
   * A request of the API as the client: `path` on the connection's own tenant (X-Forwarded-Host),
   * carrying the client's credential and nothing else (see {@link ClientCredential}). A GET, or a
   * POST of `body` as JSON.
   */
  private fetchAsClient(
    tenantSlug: string,
    credential: ClientCredential,
    path: string,
    query: Record<string, string> = {},
    { body, timeoutMs = 5000 }: { body?: unknown; timeoutMs?: number } = {}
  ): Promise<Response> {
    const url = new URL(`${this.apiBaseUrl}${path}`);
    for (const [name, value] of Object.entries(query)) url.searchParams.set(name, value);
    if (credential.token) url.searchParams.set("token", credential.token);

    const headers: Record<string, string> = {
      Accept: "application/json",
      "User-Agent": API_USER_AGENT,
      "X-Forwarded-Host": `${tenantSlug}.${this.baseDomain}`,
      // The API's response cache runs before auth and keys on the internal
      // Host, so a cached authenticated 200 could otherwise answer an
      // unauthenticated read.
      "Cache-Control": "no-cache, no-store",
    };
    if (credential.apiSecret) headers["api-secret"] = credential.apiSecret;
    if (credential.accessToken) headers["Authorization"] = `Bearer ${credential.accessToken}`;

    if (body === undefined)
      return fetch(url, { method: "GET", headers, signal: AbortSignal.timeout(timeoutMs) });
    headers["Content-Type"] = "application/json";
    return fetch(url, {
      method: "POST",
      headers,
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(timeoutMs),
    });
  }

  /**
   * Sends a classic socket the `connected` event upstream Nightscout sends once `authorize`
   * succeeds. LoopFollow takes it as a promise that every write arrives as a `dataUpdate` delta and
   * polls three times slower from then on, so it is sent only while that holds: the socket is
   * granted a v1 collection's deltas (a history-clamped credential is granted none) and the
   * tenant's storage events are reaching the bridge. A socket that is not sent it keeps its client
   * polling at its own pace.
   */
  private announceConnected(socket: BridgeSocket, catchUp = false): void {
    const { tenantSlug, legacy, connectedAnnounced, categories = [] } = socket.data;
    if (!legacy || connectedAnnounced || !tenantSlug) return;
    // NIGHTSCOUT-COMPAT: Nightscout sends `connected` on every successful authorize, since its
    // deltas always flow. Here they may not, and a client told otherwise stops refreshing.
    const families = legacyFamilies(categories);
    if (!this.relays.has(tenantSlug) || families.length === 0) return;

    socket.data.connectedAnnounced = true;
    socket.emit("connected");

    // Empty deltas prompt LoopFollow to refetch writes missed while the relay was down.
    if (catchUp && socket.data.loopFollow) {
      const delta: Payload = { delta: true };
      for (const family of families) {
        if (family !== "food") delta[DEFAULT_KEY[family]] = [];
      }
      if (Object.keys(delta).length > 1) socket.emit("dataUpdate", delta);
    }
  }

  /**
   * Records whether a tenant's storage events are reaching the bridge, and returns whether they do
   * again after a loss. `relay` names the reporter: a relay that closes after another took over its
   * slug does not end the other's.
   *
   * A classic socket waiting for the events is sent `connected` once they come; one already sent it
   * is disconnected when they stop, since it would otherwise wait on deltas that cannot arrive (see
   * {@link announceConnected}). Other clients read what they missed when the events come again, not
   * at the loss, which would leave out the writes made after that read. The web app is told to by
   * `relay_returned` and keeps its socket, since an alarm sent while it reconnects would be lost. A
   * v3 client reads only when it connects, so its transport is closed, as {@link disconnectTenant}
   * closes one.
   *
   * The first relay of a tenant is no return, but a client that waited for it longer than
   * {@link FIRST_RELAY_WAIT_MS} is told the same: it read its data that long ago.
   */
  setRelayState(tenantSlug: string | undefined, relayed: boolean, relay: object = this): boolean {
    if (!tenantSlug) return false;
    const first = relayed && !this.relays.has(tenantSlug);
    if (relayed) this.relays.set(tenantSlug, relay);
    else if (this.relays.get(tenantSlug) === relay) {
      this.relays.delete(tenantSlug);
      this.lostRelays.add(relay);
    } else return false;
    const returned = relayed && this.lostRelays.delete(relay);
    const missedEvents = (socket: BridgeSocket) =>
      returned || (first && Date.now() - socket.handshake.issued > FIRST_RELAY_WAIT_MS);

    for (const socket of this.io?.of("/").sockets.values() ?? []) {
      if (socket.data.tenantSlug !== tenantSlug) continue;
      if (!socket.data.legacy) {
        if (missedEvents(socket)) socket.emit("relay_returned");
      } else if (relayed) this.announceConnected(socket, true);
      else if (socket.data.connectedAnnounced) this.disconnectSocket(socket);
    }
    for (const socket of this.storageNsp?.sockets.values() ?? []) {
      if (socket.data.tenantSlug === tenantSlug && missedEvents(socket))
        this.disconnectSocket(socket);
    }
    return returned;
  }

  /**
   * Replays a client credential against the API's realtime admission endpoint, scoped to the
   * connection's own tenant, and returns its grant, null when the API refused the credential, or
   * `unanswered` when it gave no answer. The probe carries the client's credential and nothing
   * else: the bridge's instance key would authenticate any anonymous caller as a service.
   */
  private async probeRealtimeAdmission(
    tenantSlug: string,
    credential: ClientCredential
  ): Promise<Admission | null | Unanswered> {
    if (!this.apiBaseUrl) {
      logger.warn("Realtime admission probe has no API base URL configured");
      return null;
    }

    const admission = await this.readAsClient(tenantSlug, credential, REALTIME_ADMISSION_PATH);
    return admission === null || admission === UNANSWERED
      ? admission
      : { ...readRealtimeGrant(admission), classic: classicPermissions(admission) };
  }

  /**
   * The first of `credentials` the API admits with an admission that `suffices`, null when it
   * admits none, or `unanswered` once it gives no answer for one: a refusal of the next would say
   * nothing about that one.
   */
  private async admitFirst(
    tenantSlug: string,
    credentials: ClientCredential[],
    suffices: (admission: Admission) => boolean = () => true
  ): Promise<Admitted | null | Unanswered> {
    for (const credential of credentials) {
      const admission = await this.probeRealtimeAdmission(tenantSlug, credential);
      if (admission === UNANSWERED) return UNANSWERED;
      if (admission !== null && suffices(admission)) return { credential, admission };
    }
    return null;
  }

  /**
   * Return the Socket.IO emit target for a tenant room.
   *
   * Always scoped: an unscoped broadcast would also reach sockets that are connected but not yet
   * authorized (legacy clients mid-`authorize`), which would leak one tenant's data to them.
   */
  private emitTarget(tenantSlug?: string) {
    if (!this.io) return null;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return null;
    }
    return this.io.to(`tenant:${tenantSlug}`);
  }

  // Methods to broadcast messages to clients
  broadcastDataUpdate(data: unknown, tenantSlug?: string): void {
    const target = this.emitTarget(tenantSlug);
    if (!target || !tenantSlug) return;

    logger.debug(`Broadcasting dataUpdate to tenant ${tenantSlug}`);
    // A classic socket reads `dataUpdate` as a delta, which it is sent from the storage events.
    target.except(legacyRoom(tenantSlug)).emit("dataUpdate", data);
  }

  broadcastTrackerUpdate(data: unknown, tenantSlug?: string): void {
    this.emitToRoom(trackerRoom, "trackerUpdate", data, tenantSlug);
  }

  broadcastTrackerDefinitionUpdate(data: unknown, tenantSlug?: string): void {
    this.emitToRoom(trackerRoom, "trackerDefinitionUpdate", data, tenantSlug);
  }

  private emitToRoom(
    room: (tenantSlug: string) => string,
    event: string,
    data: unknown,
    tenantSlug?: string
  ): void {
    if (!this.io) return;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return;
    }

    logger.debug(`Broadcasting ${event} to tenant ${tenantSlug}`);
    this.io.to(room(tenantSlug)).emit(event, data);
  }

  broadcastAnnouncement(message: unknown, tenantSlug?: string): void {
    this.broadcastToBothNamespaces("announcement", message, tenantSlug);
  }

  broadcastAlarm(event: AlarmEvent, alarm: AlarmData, tenantSlug?: string): void {
    if (tenantSlug && !this.alarmLogOf(tenantSlug).send(alarm)) return;
    this.broadcastToBothNamespaces(event, withoutRaiseId(alarm), tenantSlug);
  }

  broadcastClearAlarm(clear: unknown, tenantSlug?: string): void {
    if (tenantSlug) this.alarmLogOf(tenantSlug).clears++;
    this.broadcastToBothNamespaces("clear_alarm", clear, tenantSlug);
  }

  /**
   * Clears the web app's alarm overlay while an engine alarm sounds, which `/alarm` clients hold
   * too.
   */
  broadcastOverlayClearAlarm(clear: unknown, tenantSlug?: string): void {
    if (tenantSlug) this.alarmLogOf(tenantSlug).clears++;
    this.emitTarget(tenantSlug)?.emit("clear_alarm", clear);
  }

  private readonly alarmLogs = new Map<string, AlarmLog>();

  private alarmLogOf(tenantSlug: string): AlarmLog {
    let log = this.alarmLogs.get(tenantSlug);
    if (!log) this.alarmLogs.set(tenantSlug, (log = new AlarmLog()));
    return log;
  }

  /** What the API says of a tenant's v2 alarms, or null when it cannot be asked. */
  overlayAlarms: (tenantSlug: string) => Promise<OverlayAlarms | null> = async () => null;

  /**
   * As {@link overlayAlarms}, asked again when an all-clear was relayed meanwhile, since the answer
   * may name an alarm it ended. An alarm relayed meanwhile is newer than an all-clear in the
   * answer. Null too once the tenant is gone, whose slug may be another's by then.
   */
  private async askOverlayAlarms(tenantSlug: string): Promise<OverlayAlarms | null> {
    const log = this.alarmLogOf(tenantSlug);
    for (;;) {
      const { alarms, clears } = log;
      const answer = await this.overlayAlarms(tenantSlug);
      if (this.alarmLogs.get(tenantSlug) !== log) return null;
      if (clears !== log.clears) continue;
      return answer && { ...answer, cleared: answer.cleared && alarms === log.alarms };
    }
  }

  /** How long the bridge waits before it repeats a failed question for the alarms that sound. */
  alarmQuestionRetryMs = 5_000;

  /**
   * Sends every client of a tenant the v2 alarms that were raised and still sound, and the web app
   * the all-clear that came, while the API's alarms did not reach the bridge. An alarm the bridge
   * sent before is not sent again. After a restart it does not know, and sends each that sounds.
   */
  async catchUpAlarms(
    tenantSlug: string | undefined,
    retries = ALARM_QUESTION_RETRIES
  ): Promise<void> {
    if (!tenantSlug) return;
    const log = this.alarmLogOf(tenantSlug);
    try {
      const answer = await this.askOverlayAlarms(tenantSlug);
      if (!answer) return;
      if (answer.cleared) this.emitTarget(tenantSlug)?.emit("clear_alarm", { clear: true });
      for (const { event, alarm } of answer.sounding) this.broadcastAlarm(event, alarm, tenantSlug);
      log.asked();
    } catch (error) {
      logger.error(`Failed to ask what alarms of tenant ${tenantSlug} sound:`, error);
      if (retries === 0) return;
      setTimeout(() => {
        if (this.alarmLogs.get(tenantSlug) === log)
          void this.catchUpAlarms(tenantSlug, retries - 1);
      }, this.alarmQuestionRetryMs).unref();
    }
  }

  /** Sends a page that connects the all-clear it missed, then as {@link soundMissedAlarms}. */
  private async catchUpPage(socket: BridgeSocket): Promise<void> {
    const { tenantSlug } = socket.data;
    if (!tenantSlug || socket.data.tenantRelay !== true) return;
    const missed = this.alarmLogOf(tenantSlug).missedByNewClient();
    try {
      const answer = await this.askOverlayAlarms(tenantSlug);
      if (!answer || !socket.rooms.has(`tenant:${tenantSlug}`)) return;
      if (answer.cleared) socket.emit("clear_alarm", { clear: true });
      this.soundMissedAlarms(socket, answer, missed);
    } catch (error) {
      logger.error(`Failed to ask what alarms of tenant ${tenantSlug} sound:`, error);
    }
  }

  /** Sends a client that connects the alarms of `missed` that still sound. */
  private soundMissedAlarms(
    socket: BridgeSocket,
    answer: OverlayAlarms,
    missed: ReadonlySet<string>
  ): void {
    for (const { event, alarm } of answer.sounding) {
      const raiseId = stringField(alarm, RAISE_ID_FIELD);
      if (raiseId !== undefined && missed.has(raiseId)) socket.emit(event, withoutRaiseId(alarm));
    }
  }

  broadcastNotification(notification: unknown, tenantSlug?: string): void {
    this.broadcastToBothNamespaces("notification", notification, tenantSlug);
  }

  /**
   * Pings the `/overview` sockets that follow `tenantId` that its data changed. The ping names the
   * tenant and nothing else, so a socket can only learn to read the overview again. A follower is
   * pinged for a relayed `dataUpdate`, a storage event of a collection {@link overviewReads}, a
   * tracker or tracker definition change, and an alarm raised or cleared, including one its own
   * access does not read: it learns that the tenant changed, never what.
   */
  broadcastOverviewUpdate(tenantId?: string): void {
    if (!this.overviewNsp || !tenantId) return;
    this.overviewNsp.to(overviewRoom(tenantId)).emit("overviewUpdate", { tenantId });
  }

  /** Emit an event to a tenant's `/alarm` subscribers alone, as the API's engine alarms go out. */
  broadcastToAlarmNamespace(
    event: AlarmEvent | "clear_alarm",
    payload: unknown,
    tenantSlug?: string
  ): void {
    if (!this.alarmNsp) return;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return;
    }

    logger.debug(`Broadcasting ${event} to /alarm for tenant ${tenantSlug}`);
    this.alarmNsp.to(alarmRoom(tenantSlug)).emit(event, payload);
  }

  /**
   * Emit an announcement someone wrote as a treatment to the tenant's `/alarm` subscribers that may
   * read treatments.
   */
  broadcastTreatmentAnnouncement(announcement: unknown, tenantSlug?: string): void {
    if (!this.alarmNsp) return;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return;
    }
    this.alarmNsp.to(treatmentAnnouncementRoom(tenantSlug)).emit("announcement", announcement);
  }

  private broadcastToBothNamespaces(event: string, payload: unknown, tenantSlug?: string): void {
    const target = this.emitTarget(tenantSlug);
    if (!target || !tenantSlug) return;

    logger.debug(`Broadcasting ${event} to tenant ${tenantSlug}`);
    target.emit(event, payload);
    this.alarmNsp?.to(alarmRoom(tenantSlug)).emit(event, payload);
  }

  /**
   * Emit a storage event to the sockets granted its category, read from `colName`. An event naming
   * no category reaches no default-namespace socket: the tenant room holds members whose scopes do
   * not cover every category. An event flagged {@link BEYOND_CLOCK_SKEW_FIELD} skips those sockets
   * alone: classic deltas and v3 `/storage` clients get it without the flag. Classic sockets, in
   * the category's room or not, and `/storage` clients get {@link compatibleEvent}. An event
   * flagged {@link WITHHELD_FROM_V3_FIELD} skips the `/storage` clients.
   */
  broadcastStorageEvent(eventType: StorageEventType, payload: Payload, tenantSlug?: string): void {
    if (!this.io) return;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return;
    }

    const clientCount = this.clients.size;
    logger.debug(
      `Broadcasting storage ${eventType} event to ${clientCount} connected clients (tenant: ${tenantSlug})`
    );

    if (clientCount === 0) {
      // This is normal while the service starts or a connector catches up
      // before anyone opens the UI. Keep it at debug level so a backfill does
      // not turn hundreds of harmless undeliverable events into a log storm.
      logger.debug("No Socket.IO clients connected - event will not be delivered to frontend");
    }

    const {
      [BEYOND_CLOCK_SKEW_FIELD]: beyondClockSkew,
      [WITHHELD_FROM_V3_FIELD]: withheldFromV3,
      ...data
    } = payload;
    const broadcastCollection = stringField(data, "colName") ?? stringField(data, "collection");
    if (!broadcastCollection) return;

    const compatible = compatibleEvent(data);
    if (beyondClockSkew !== true) {
      const room = this.io.to(categoryRoom(tenantSlug, broadcastCollection));
      const family = legacyFamily(broadcastCollection);
      if (compatible === data || !family) {
        room.emit(eventType, data);
      } else {
        const classicRoom = legacyFamilyRoom(tenantSlug, family);
        room.except(classicRoom).emit(eventType, data);
        this.io.to(classicRoom).emit(eventType, compatible);
      }
    }
    this.legacyDeltas.add(tenantSlug, eventType, compatible);

    // Fan out to v3 `/storage` namespace clients (AAPS, xDrip+, ...). Each
    // spelling of the collection has its own room and its own `colName`, since
    // AAPS routes the event by reading `colName` from the payload. A socket
    // joins one spelling only, so it never receives the event twice.
    if (this.storageNsp && withheldFromV3 !== true) {
      for (const clientCollection of clientCollectionNames(broadcastCollection)) {
        this.storageNsp
          .to(storageRoom(tenantSlug, clientCollection))
          .emit(eventType, { ...compatible, colName: clientCollection });
      }
    }
  }

  /**
   * Emit an in-app notification only to the room of the subject it belongs to. A relayed event that
   * carries no recipient is dropped, never falling back to the tenant room: the tenant room holds
   * every member, so a fallback would deliver one member's notification to all of them.
   */
  broadcastInAppNotification(
    eventType: "notificationCreated" | "notificationArchived" | "notificationUpdated",
    data: unknown,
    tenantSlug?: string,
    subjectId?: string,
    kind?: string
  ): void {
    if (!this.io) return;
    if (!tenantSlug) {
      logger.warn("Refusing to broadcast without a tenant slug");
      return;
    }
    if (!subjectId || !kind) {
      logger.debug(`Not broadcasting ${eventType}: no subject id or kind for tenant ${tenantSlug}`);
      return;
    }

    const room = notificationRoom(tenantSlug, subjectId, kind);
    logger.debug(`Broadcasting ${eventType} to ${room}`);
    this.io.to(room).emit(eventType, data);
  }

  broadcastSyncProgress(data: unknown, tenantSlug?: string): void {
    this.emitToRoom(connectorRoom, "syncProgress", data, tenantSlug);
  }

  broadcastConfigChanged(data: unknown, tenantSlug?: string): void {
    this.emitToRoom(connectorRoom, "configChanged", data, tenantSlug);
  }

  // Get server statistics
  getStats(): ServerStats {
    return {
      connectedClients: this.clients.size,
      clients: Array.from(this.clients.values()),
      uptime: process.uptime(),
    };
  }

  setApexTenantSlug(slug: string | null): void {
    this.apexTenantSlug = slug;
  }

  /**
   * Called with the tenant of every socket the API admits, so the bridge can open a relay for a
   * tenant created since it last read the tenant list.
   */
  onTenantAdmitted: (tenantSlug: string) => void = () => {};

  /**
   * Called with the tenants of every `/overview` ticket admitted, so the bridge can open a relay
   * for a tenant created since it last read the tenant list and ping its followers.
   */
  onOverviewAdmitted: (tenantIds: string[]) => void = () => {};

  /**
   * Whether `tenantId` is the tenant `tenantSlug` names now. Refuses every ticket until it is wired
   * to the bridge's tenant list.
   */
  isCurrentTenant: (tenantSlug: string, tenantId: string) => Promise<boolean> = async () => false;

  /**
   * Whether `tenantId` is the tenant `tenantSlug` names right now, from what the bridge already
   * holds. Asked straight after an `await` to close the window in which a tenant list read removed
   * or recreated the slug. Refuses every ticket until it is wired to the bridge's tenant list.
   */
  holdsTenantNow: (tenantSlug: string, tenantId: string) => boolean = () => false;

  /**
   * Awaited when a connection arrives on the apex while the apex serves no tenant, before it is
   * refused: an install's first tenant is created after the bridge starts.
   */
  onApexUnresolved: () => Promise<void> = async () => {};

  private async resolveTenant(host: string | undefined): Promise<string | null> {
    const tenant = hostTenant(host, this.baseDomain);
    if (tenant !== APEX) return tenant;
    if (this.apexTenantSlug === null) await this.onApexUnresolved();
    return this.apexTenantSlug;
  }

  /**
   * Takes every socket bound to a tenant out of its rooms at once, then closes its transport, in
   * every namespace. A transport may finish closing only once its buffer drains. A client
   * reconnects from a closed transport and goes through its handshake again, where a browser
   * fetches a fresh ticket; a server-side disconnect would leave it closed for good.
   */
  disconnectTenant(tenantSlug: string): void {
    this.alarmLogs.delete(tenantSlug);
    for (const nsp of [this.io?.of("/"), this.storageNsp, this.alarmNsp]) {
      for (const socket of nsp?.sockets.values() ?? []) {
        if (socket.data.tenantSlug !== tenantSlug && socket.data.pendingTenantSlug !== tenantSlug)
          continue;
        this.disconnectSocket(socket);
      }
    }
  }

  private disconnectSocket(socket: BridgeSocket): void {
    for (const room of [...socket.rooms]) {
      if (room !== socket.id) socket.leave(room);
    }
    socket.conn.close();
  }

  getIO(): BridgeServer | null {
    return this.io;
  }

  /**
   * Resolve the tenant for a v3-namespace connection (AAPS, xDrip+, ...) from the handshake Host.
   * Unlike browser connections on the default namespace, these clients carry no signed handshake
   * ticket — they authenticate in-band via the `subscribe` event — so the handshake only resolves
   * the tenant and admits the socket unauthorized, exactly like the legacy `authorize` path.
   * Returns the slug, or null when the host resolves to no tenant. Exposed for unit testing.
   */
  resolveNamespaceTenant(socket: BridgeSocket): Promise<string | null> {
    return this.resolveTenant(pickHandshakeHost(socket.handshake.headers));
  }

  /**
   * Replay an AAPS access token against the API to authorize a v3-namespace `subscribe`. This
   * mirrors the legacy `handleAuthorize` probe (#547): the token is sent to the API scoped to the
   * connection's own tenant via X-Forwarded-Host, and the API applies its per-tenant,
   * per-collection read policy (each v3 endpoint carries its own `RequireScope`). The probe carries
   * the client's credential and nothing else — never the bridge's instance key, which would
   * authenticate any anonymous caller as a service.
   *
   * Returns `granted` when the API accepts the token for that tenant + endpoint, `unknown` when it
   * does not know the token, `refused` when the token may not read there or reads the last 24 hours
   * only, and `unanswered` when it gave no answer. An event carries a record of any age, so a
   * clamped token catches up through its own reads.
   */
  async probeAccessToken(
    accessToken: string,
    tenantSlug: string,
    endpointPath: string
  ): Promise<"granted" | "unknown" | "refused" | Unanswered> {
    if (!this.apiBaseUrl) {
      logger.warn("v3 namespace auth probe has no API base URL configured");
      return "refused";
    }
    if (!isSendable({ accessToken })) return "unknown";
    try {
      // v3 reads any parameter but its own (`limit`, `sort`, ...) as a field filter, which the
      // API matches over up to the tenant's whole history.
      const probe = await this.fetchAsClient(tenantSlug, { accessToken }, endpointPath, {
        limit: "1",
      });
      if (probe.ok) return probe.headers.has(HISTORY_CLAMPED_HEADER) ? "refused" : "granted";
      if (!isAnswer(probe.status)) return UNANSWERED;
      return probe.status === 401 ? "unknown" : "refused";
    } catch (error) {
      const reason = error instanceof Error ? error.message : String(error);
      logger.warn(`v3 namespace auth probe failed: ${reason}`);
      return UNANSWERED;
    }
  }

  /**
   * Nightscout v3 `/storage` namespace. AAPS connects to `<url>/storage` and, on connect, emits
   * `subscribe` with its access token and the collections it wants. On a successful auth the socket
   * joins a per-collection room and subsequently receives `create` / `update` / `delete` events
   * fanned out by {@link broadcastStorageEvent}.
   *
   * Auth is in-band (the `subscribe` event), not at the handshake, because AAPS sends the token as
   * a JSON field — there is no signed ticket path for native uploaders.
   */
  private setupStorageNamespace(): void {
    if (!this.io) return;
    this.storageNsp = this.io.of("/storage");

    // Admit the socket unauthorized; the tenant is resolved for room routing
    // but no room is joined until `subscribe` succeeds.
    this.useHandshake(this.storageNsp, async (socket, next) => {
      const tenantSlug = await this.resolveNamespaceTenant(socket);
      if (!tenantSlug) {
        logger.warn(`Rejecting /storage connection ${socket.id}: no resolvable tenant`);
        return next(new Error("tenant_unresolved"));
      }
      socket.data.pendingTenantSlug = tenantSlug;
      next();
    });

    this.storageNsp.on("connection", (socket: BridgeSocket) => {
      logger.info(`v3 /storage client connected: ${socket.id}`);

      socket.on("subscribe", async (payload: unknown, ack?: unknown) => {
        await this.handleStorageSubscribe(socket, payload, ackOf(ack));
      });

      socket.on("disconnect", (reason: string) => {
        clearTimeout(socket.data.readmissionTimer);
        logger.info(`v3 /storage client disconnected: ${socket.id}, reason: ${reason}`);
      });
    });
  }

  /**
   * Handle the v3 `/storage` `subscribe` event. Exposed for unit testing.
   *
   * Each requested collection is probed independently against its own v3 read endpoint, so a token
   * with read access to `entries` but not `treatments` only joins the `entries` room. A token
   * denied for every collection is rejected outright — and the socket is disconnected so the client
   * has to re-establish the connection (going back through TLS/transport) rather than immediately
   * retrying `subscribe` as a credential-guessing oracle.
   *
   * A collection the API gave no answer for (timeout, 5xx, unreachable) is neither joined nor
   * refused: re-admission probes it again and joins it once the API grants it, so an outage never
   * reads as a refusal.
   *
   * A socket may subscribe again: the collections add up, and one it already holds is held on the
   * later token from then on.
   */
  handleStorageSubscribe(socket: BridgeSocket, payload: unknown, ack?: Ack): Promise<void> {
    return this.inTurn(socket, () => this.subscribeStorage(socket, payload, ack));
  }

  private async subscribeStorage(socket: BridgeSocket, payload: unknown, ack?: Ack): Promise<void> {
    const refuse = (message: string) => {
      logger.warn(`/storage subscribe denied for ${socket.id} (tenant ${tenantSlug}): ${message}`);
      ack?.({ success: false, message });
      socket.disconnect(true);
    };

    const tenantSlug = subscribingTenant(socket);
    if (!tenantSlug) return refuse("no resolvable tenant");

    const accessToken = stringField(payload, "accessToken");
    if (!accessToken) return refuse(BAD_ACCESS_TOKEN);

    // Normalize the requested collections to the known v3 set, preserving order,
    // dropping anything unrecognized and keeping the first spelling of a
    // collection requested under two.
    const requested = isRecord(payload) ? payload.collections : undefined;
    const candidates: StorageCollection[] = Array.isArray(requested)
      ? requested
          .filter((c): c is string => typeof c === "string")
          .filter(isStorageCollection)
          .filter(
            (name, i, all) =>
              all.findIndex((other) => collectionIdentity(other) === collectionIdentity(name)) === i
          )
      : DEFAULT_STORAGE_COLLECTIONS;

    const answers = await Promise.all(
      candidates.map((collection) =>
        this.probeAccessToken(accessToken, tenantSlug, COLLECTION_READ_ENDPOINT[collection])
      )
    );
    const authorized = candidates.filter((_, i) => answers[i] === "granted");
    const unanswered = candidates.filter((_, i) => answers[i] === UNANSWERED);

    if (authorized.length === 0 && unanswered.length === 0) {
      return refuse(
        answers.length > 0 && answers.every((answer) => answer === "unknown")
          ? BAD_ACCESS_TOKEN
          : "Unauthorized to receive any collection"
      );
    }

    const { readmission } = socket.data;
    const collections =
      readmission?.kind === "storage"
        ? readmission.collections
        : new Map<string, StorageSubscription>();
    for (const collection of authorized)
      this.holdCollection(socket, tenantSlug, collections, collection, accessToken);
    for (const collection of unanswered) {
      const held = collections.get(collection);
      if (held) held.awaiting = accessToken;
      else collections.set(collection, { awaiting: accessToken });
    }
    socket.data.tenantSlug = tenantSlug;
    socket.data.pendingTenantSlug = undefined;
    if (authorized.length > 0) this.onTenantAdmitted(tenantSlug);
    socket.data.readmission = { kind: "storage", collections };
    this.scheduleReadmissionWithin(socket, storageRecheckDelay(collections));
    logger.info(
      `/storage client ${socket.id} subscribed for tenant ${tenantSlug}: ${authorized.join(", ")}` +
        (unanswered.length > 0 ? ` (awaiting the API for ${unanswered.join(", ")})` : "")
    );
    ack?.({ success: true, collections: authorized });
  }

  /**
   * Nightscout v3 `/alarm` namespace. AAPS connects to `<url>/alarm` and emits `subscribe` with its
   * access token, a web client with its API secret or JWT; thereafter it receives `alarm`,
   * `urgent_alarm`, `announcement`, and `clear_alarm` events. It may also emit a positional `ack`
   * (level, group, silenceTime) to silence an alarm.
   *
   * `onAlarmAck` is invoked when a client acks an alarm; it defaults to a no-op log because
   * forwarding to the API's AlarmHub requires the per-tenant SignalR client, which the server
   * doesn't hold a reference to. Callers (the bridge setup) can override it to wire up the
   * forward.
   */
  onAlarmAck: (
    tenantSlug: string,
    level: number,
    group: string,
    silenceTime: number,
    subscriber: AlarmAckSubscriber
  ) => void = (tenantSlug, level, group, silenceTime) => {
    logger.info(
      `/alarm ack received (tenant ${tenantSlug}): level=${level} group=${group} silence=${silenceTime}ms (not forwarded)`
    );
  };

  /**
   * The tenant's alarm still sounding, as the event and payload an `/alarm` subscriber hears, or
   * null. The bridge setup wires it to the tenant's SignalR client.
   */
  currentAlarm: (tenantSlug: string) => Promise<{ event: AlarmEvent; alarm: unknown } | null> =
    async () => null;

  private setupAlarmNamespace(): void {
    if (!this.io) return;
    this.alarmNsp = this.io.of("/alarm");

    this.useHandshake(this.alarmNsp, async (socket, next) => {
      const tenantSlug = await this.resolveNamespaceTenant(socket);
      if (!tenantSlug) {
        logger.warn(`Rejecting /alarm connection ${socket.id}: no resolvable tenant`);
        return next(new Error("tenant_unresolved"));
      }
      socket.data.pendingTenantSlug = tenantSlug;
      next();
    });

    this.alarmNsp.on("connection", (socket: BridgeSocket) => {
      logger.info(`v3 /alarm client connected: ${socket.id}`);

      socket.on("subscribe", async (payload: unknown, ack?: unknown) => {
        await this.handleAlarmSubscribe(socket, payload, ackOf(ack));
      });

      // Positional ack: AAPS emits ("ack", level, group, silenceTime) — three
      // separate arguments, not a JSON object (matches cgm-remote-monitor).
      socket.on("ack", (level: unknown, group: unknown, silenceTime: unknown) => {
        this.handleAlarmAck(socket, level, group, silenceTime);
      });

      socket.on("disconnect", (reason: string) => {
        clearTimeout(socket.data.readmissionTimer);
        logger.info(`v3 /alarm client disconnected: ${socket.id}, reason: ${reason}`);
      });
    });
  }

  /**
   * Handle a v3 `/alarm` `ack`. The bridge forwards it on its own AlarmHub connection, which the
   * API always lets ack, so the subscriber's own right to silence the tenant's alarms is checked
   * here, and the subscriber is named with the ack so the alarm's timeline records it rather than
   * the bridge. Exposed for unit testing.
   */
  handleAlarmAck(socket: BridgeSocket, level: unknown, group: unknown, silenceTime: unknown): void {
    const tenantSlug = socket.data.tenantSlug;
    if (!tenantSlug) return;
    if (socket.data.mayAck !== true) {
      logger.warn(
        `/alarm ack from ${socket.id} (tenant ${tenantSlug}) dropped: its credential may not silence alarms`
      );
      return;
    }
    this.onAlarmAck(
      tenantSlug,
      ackNumber(level),
      ackText(group),
      ackNumber(silenceTime),
      socket.data.ackSubscriber ?? {}
    );
  }

  /**
   * Handle the v3 `/alarm` `subscribe` event. Exposed for unit testing.
   *
   * On failure the socket is disconnected so the client has to re-establish the connection rather
   * than immediately retrying `subscribe` as a credential-guessing oracle.
   */
  async handleAlarmSubscribe(socket: BridgeSocket, payload: unknown, ack?: Ack): Promise<void> {
    let joinedTenant: string | undefined;
    await this.inTurn(socket, async () => {
      joinedTenant = await this.subscribeAlarm(socket, payload, ack);
    });
    // Outside the turn, so a replay the API is slow to answer holds up no later subscribe.
    if (joinedTenant) await this.replayCurrentAlarm(socket, joinedTenant);
  }

  /**
   * One `/alarm` subscribe. Resolves to the tenant whose alarm room the socket newly joined, if
   * any.
   */
  private async subscribeAlarm(
    socket: BridgeSocket,
    payload: unknown,
    ack?: Ack
  ): Promise<string | undefined> {
    const refuse = (message: string) => {
      logger.warn(`/alarm subscribe denied for ${socket.id} (tenant ${tenantSlug})`);
      ack?.({ success: false, message });
      socket.disconnect(true);
    };

    const tenantSlug = subscribingTenant(socket);
    if (!tenantSlug) {
      refuse("no resolvable tenant");
      return undefined;
    }

    const credentials = alarmCredentials(payload);
    const { readmission } = socket.data;
    const subscribed = readmission?.kind === "alarm" ? readmission : undefined;
    const succeed = () =>
      ack?.({
        success: true,
        message: "Subscribed for alarms",
        ...(stringField(payload, "accessToken")
          ? {}
          : { read: true, ack: socket.data.mayAck === true }),
      });

    const admitted = await this.admitFirst(tenantSlug, credentials, joinsAlarms);
    if (admitted === UNANSWERED && subscribed?.credential) {
      subscribed.awaiting = credentials;
      this.scheduleReadmissionWithin(socket, UNANSWERED_COLLECTION_RETRY_MS);
      succeed();
      return undefined;
    }
    if (admitted === null || admitted === UNANSWERED) {
      refuse(BAD_ACCESS_TOKEN);
      return undefined;
    }

    const heardAlarms = subscribed?.credential !== undefined;
    this.holdAlarms(socket, tenantSlug, admitted);
    socket.data.tenantSlug = tenantSlug;
    socket.data.pendingTenantSlug = undefined;
    this.onTenantAdmitted(tenantSlug);
    this.scheduleReadmission(socket, ADMISSION_RECHECK_INTERVAL_MS);
    logger.info(`/alarm client ${socket.id} subscribed for tenant ${tenantSlug}`);
    succeed();
    return heardAlarms ? undefined : tenantSlug;
  }

  /** Gives an `/alarm` socket what its latest admission grants beyond the alarms themselves. */
  private applyAlarmGrant(socket: BridgeSocket, tenantSlug: string, grant: RealtimeGrant): void {
    socket.data.mayAck = grant.mayAck;
    socket.data.ackSubscriber = ackSubscriberOf(grant);
    const room = treatmentAnnouncementRoom(tenantSlug);
    if (storageCategories(grant).includes("treatments")) socket.join(room);
    else socket.leave(room);
  }

  /**
   * The API raises an alarm once, so a socket that subscribes after it was raised hears it only
   * from this replay.
   */
  private async replayCurrentAlarm(socket: BridgeSocket, tenantSlug: string): Promise<void> {
    void this.replayMissedAlarms(socket, tenantSlug);
    try {
      const current = await this.currentAlarm(tenantSlug);
      if (current && holdsAlarms(socket)) socket.emit(current.event, current.alarm);
    } catch (error) {
      logger.error(`Failed to replay the sounding alarm to /alarm client ${socket.id}:`, error);
    }
  }

  /** As {@link soundMissedAlarms}, for a socket that subscribes to `/alarm`. */
  private async replayMissedAlarms(socket: BridgeSocket, tenantSlug: string): Promise<void> {
    const missed = this.alarmLogOf(tenantSlug).missedByNewClient();
    if (missed.size === 0) return;
    try {
      const answer = await this.askOverlayAlarms(tenantSlug);
      if (answer && holdsAlarms(socket)) this.soundMissedAlarms(socket, answer, missed);
    } catch (error) {
      logger.error(`Failed to replay the v2 alarms to /alarm client ${socket.id}:`, error);
    }
  }

  /**
   * The cross-tenant overview namespace. A browser holding the People page connects to
   * `<origin>/overview` with an overview ticket (see handshake-ticket.ts) and hears only
   * `overviewUpdate` for the tenants the ticket names. It is not bound to a tenant, so it serves
   * the apex whatever tenant the apex resolves to, and no message from the socket is handled.
   */
  private setupOverviewNamespace(): void {
    if (!this.io) return;
    this.overviewNsp = this.io.of("/overview");

    this.useHandshake(this.overviewNsp, (socket, next) =>
      this.authorizeOverviewHandshake(socket, next)
    );

    this.overviewNsp.on("connection", (socket: BridgeSocket) => {
      this.joinOverviewRooms(socket, socket.data.overviewTenantIds ?? []);
      socket.on("disconnect", () => {
        clearTimeout(socket.data.readmissionTimer);
      });
    });
  }

  /**
   * Admits an `/overview` handshake that presents an overview ticket for the host it arrived on.
   * Exposed for unit testing.
   */
  authorizeOverviewHandshake(socket: BridgeSocket, next: (err?: Error) => void): void {
    const ticket = verifyOverviewTicket(
      this.signingSecret,
      stringField(socket.handshake.auth, "token")
    );
    if (!ticket || !this.arrivedOn(socket, ticket.h)) {
      logger.warn(
        `Rejecting /overview connection ${socket.id}: no valid overview ticket for its host`
      );
      return next(new Error("unauthorized"));
    }
    socket.data.overviewTenantIds = ticket.tenantIds;
    socket.data.overviewSubjectId = ticket.subjectId;
    socket.data.readmission = { kind: "overview" };
    this.onOverviewAdmitted(ticket.tenantIds);
    this.scheduleReadmission(socket, ticket.exp - Date.now());
    next();
  }

  /**
   * Moves an `/overview` socket onto the rooms of the tenants its latest ticket names, leaving any
   * it no longer names. A follower whose access is removed keeps its room until its ticket lapses
   * and the fresh one drops it, up to one ticket lifetime: the ping names only the tenant, and the
   * overview read it prompts checks access again.
   */
  private joinOverviewRooms(socket: BridgeSocket, tenantIds: string[]): void {
    const after = new Set(tenantIds.map(overviewRoom));
    for (const room of [...socket.rooms]) {
      if (room !== socket.id && !after.has(room)) socket.leave(room);
    }
    for (const room of after) socket.join(room);
    socket.data.overviewTenantIds = tenantIds;
  }

  /** One re-check of an `/overview` socket: its fresh ticket's tenants replace its rooms. */
  private async readmitOverview(socket: BridgeSocket): Promise<number | null> {
    const answer = await this.askForTicket(socket);
    if (answer === "retry" || answer === "refused") return this.withoutFreshTicket(socket, answer);

    const ticket = verifyOverviewTicket(this.signingSecret, answer.token);
    if (
      !ticket ||
      !this.arrivedOn(socket, ticket.h) ||
      ticket.subjectId !== socket.data.overviewSubjectId
    ) {
      return this.withoutFreshTicket(socket, "refused");
    }
    socket.data.ticketGraceUntil = undefined;
    this.joinOverviewRooms(socket, ticket.tenantIds);
    this.onOverviewAdmitted(ticket.tenantIds);
    return ticket.exp - Date.now();
  }

  async stop(): Promise<void> {
    this.legacyDeltas.clear();
    if (this.io) {
      await this.io.close();
      logger.info("Socket.IO server stopped");
    }
  }
}

export default SocketIOServer;
