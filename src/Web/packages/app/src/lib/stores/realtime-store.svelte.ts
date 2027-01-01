// Real-time data store using Svelte 5 Runes and WebSocket integration
import { WebSocketClient } from "#lib/websocket/websocket-client.svelte.js";
import { entryIdentity, unseenEntries } from "./entry-identity";
import { markedRead } from "./notification-read";
import { answerOf } from "./read-answer";
import { serverTime } from "./server-clock.svelte";
import { readingKey, type FirstReading, type HeldReading } from "./first-reading";
import {
  GlucoseList,
  NoteList,
  RecordList,
  type WindowListOptions,
  entryRecordId,
  newestCapped,
  newestFirst,
  type ReadGap,
  type StorageAction,
} from "./window-list.svelte";
import {
  DAY_MS,
  initialReadWindows,
  initialReadsClock,
  initialReadsStash,
  releaseInitialReads,
} from "./initial-reads";
import { relativeAge, toDate } from "#lib/utils/formatting.js";
import { afterNextPaint } from "#lib/utils/after-next-paint.js";
import type {
  Entry,
  WebSocketConfig,
  DataUpdateEvent,
  StorageEvent,
  AnnouncementEvent,
  AlarmEvent,
  TrackerUpdateEvent,
  TrackerDefinitionUpdateEvent,
  SyncProgressEvent,
} from "#lib/websocket/types.js";
import type {
  TrackerInstanceDto,
  TrackerDefinitionDto,
  LegacyCoverageDto,
  LegacyFallbackDto,
  LegacyFallbacksDto,
  InAppNotificationDto,
  Bolus,
  CarbIntake,
  BGCheck,
  Note,
  DeviceEvent,
  BasalInjection,
  ChartThresholdsDto,
  SensorGlucose,
  SensorGlucoseClient,
} from "#lib/api/index.js";

/** A Nightscout device status document, as far as the store reads one. */
interface DeviceStatus {
  _id?: string;
  mills?: number;
}
import { AlarmUrgency, TrackerRealtimeAction } from "#lib/api/index.js";
import { loudLevel } from "#lib/utils/severity-style.js";
import { reachedStep } from "#lib/components/trackers/schedule.js";
import { mergeEntryRecords, type EntryRecord } from "#lib/constants/entry-categories.js";
import { toast } from "svelte-sonner";
import { isErrorStatus, presentConnection } from "./connection-indicator.svelte";
import * as alarmState from "#lib/stores/alarm-state.svelte.js";
import { closeAlertNotification, raiseAlertNotification } from "./alert-notifications.svelte";
import { getContext, setContext, untrack } from "svelte";
import {
  basalInjectionClient,
  bgCheckClient,
  bolusClient,
  carbIntakeClient,
  currentTherapyStateClient,
  deviceEventClient,
  noteClient,
  notificationsClient,
  sensorGlucoseClient,
  trackerLegacyFallbacksClient,
  trackersClient,
} from "#lib/api/browser-clients.js";
import { isEntryDocument } from "#lib/websocket/payloads.js";
import { isRecord } from "#lib/utils/type-guards.js";
import {
  SyncPhase,
  type GlucoseStatus,
  type SensorRangeSide,
  type V4SummaryResponse,
} from "@nocturne/api-client";
import { measuredMgdl, rangeSideOf } from "#lib/utils/shown-glucose.svelte.js";
import { NightscoutEventType } from "#lib/constants/nightscout-event-types.js";
import { toIsoString } from "#lib/utils/api-date.js";
import { isRefusal } from "#lib/forms/submit-error.js";
import { singleFlightWithRerun } from "#lib/utils/single-flight.js";
import { resolveChartThresholds, type ChartThresholds } from "@nocturne/charts/core";
import { plural } from "#lib/utils/plural.js";

/**
 * Normalize a V4 SensorGlucose DTO (REST shape: `id` + `mgdl`, no `_id`/`sgv`) into the Entry shape
 * the store uses. `_id` is the id the reading is served under on the legacy surfaces, which is the
 * one the realtime broadcast carries, so REST-backfilled and live-pushed copies pair by id.
 */
export function sensorGlucoseToEntry(sg: SensorGlucose): Entry {
  // `trend` is dropped: SensorGlucose names it (GlucoseTrend) where Entry holds
  // the legacy numeric code, and nothing reads it off a store entry.
  const { createdAt, trend: _trend, ...rest } = sg;
  return {
    ...rest,
    createdAt: toIsoString(createdAt) ?? undefined,
    _id: sg.legacyApiId,
    recordId: sg.id,
    type: "sgv",
    sgv: sg.mgdl,
    data_source: sg.dataSource,
  };
}

/** How many readings the recent-readings list shows, and so the fewest the store starts from. */
export const RECENT_READINGS = 5;

/**
 * The readings the store starts from: those since `from`. That is the sidebar sparkline's window
 * ({@link GLUCOSE_WINDOW_HOURS}) on the first load, and the last day when the store starts again
 * after a longer gap, since the dashboard chart draws the store's readings over the ones it loaded.
 * The read names no upper end and the server ends it at the clock-skew bound, so it returns a
 * reading stamped a few minutes ahead of the browser's clock and leaves out one stamped hours
 * ahead. An uploader that has been quiet for most of the window still has a current reading, delta
 * and recent list to show, so a sparse window is topped up with the newest readings. A failed read
 * rejects: the caller tells it from a window with no readings.
 */
export async function loadInitialGlucose(
  sensorGlucose: SensorGlucoseClient,
  from: string
): Promise<Entry[]> {
  const recent = pageRows(await sensorGlucose.getTrusted(from, undefined, ENTRY_CAP)).map(
    sensorGlucoseToEntry
  );
  if (recent.length >= RECENT_READINGS) return recent;
  const latest = pageRows(
    await sensorGlucose.getTrusted(undefined, undefined, RECENT_READINGS)
  ).map(sensorGlucoseToEntry);
  return [...recent, ...unseenEntries(recent, latest)];
}

function pageRows<T>(page: { data?: T[] }): T[] {
  return page.data ?? [];
}

/** The most records each care array holds. */
const CARE_RECORD_CAP = 500;
/** The most glucose entries the store holds. */
const ENTRY_CAP = 1000;
/** The most device statuses the store holds. */
const DEVICE_STATUS_CAP = 100;

const REALTIME_STORE_KEY = "nocturne:app:realtime-store";

/** How a list's first read ended: with a list (possibly empty), with an error, or refused. */
export type ListRead = "loaded" | "failed" | "refused";

/**
 * The reads a page can draw an empty state from. `trackers` is the definitions and the running
 * instances, which are read and drawn together. `glucose` is the readings, which the entries array
 * holds; `therapyState` is the reservoir, link battery, their time, the sensor's own readings, and
 * the chart thresholds.
 */
export const READ_LISTS = [
  "notifications",
  "trackers",
  "glucose",
  "therapyState",
  "boluses",
  "carbIntakes",
  "bgChecks",
  "notes",
  "deviceEvents",
  "basalInjections",
] as const;

export type ReadList = (typeof READ_LISTS)[number];

/** The lists that keep their own rows, reads and gaps. */
function createLists() {
  const careOptions = <T extends { id?: string; mills?: number }>(
    name: string,
    client: () => {
      getAll(from: string, to: string, limit: number): Promise<{ data?: T[]; withheld?: boolean }>;
    }
  ): WindowListOptions<T> => ({
    name,
    cap: CARE_RECORD_CAP,
    read: (from, to, limit) =>
      client()
        .getAll(from, to, limit)
        .then((page) => (page.withheld ? "refused" : pageRows(page))),
  });
  return {
    glucose: new GlucoseList({
      name: "glucose",
      cap: ENTRY_CAP,
      read: async (from, to, limit) =>
        pageRows(await sensorGlucoseClient().getTrusted(from, to, limit)).map(sensorGlucoseToEntry),
      firstRead: {
        from: (nowMs) => initialReadWindows(nowMs).glucoseFrom,
        read: (from) => loadInitialGlucose(sensorGlucoseClient(), from),
      },
    }),
    boluses: new RecordList(careOptions<Bolus>("boluses", () => bolusClient())),
    carbIntakes: new RecordList(careOptions<CarbIntake>("carbIntakes", () => carbIntakeClient())),
    bgChecks: new RecordList(careOptions<BGCheck>("bgChecks", () => bgCheckClient())),
    notes: new NoteList(careOptions<Note>("notes", () => noteClient())),
    deviceEvents: new RecordList(
      careOptions<DeviceEvent>("deviceEvents", () => deviceEventClient())
    ),
    basalInjections: new RecordList(
      careOptions<BasalInjection>("basalInjections", () => basalInjectionClient())
    ),
  };
}

type StoreLists = ReturnType<typeof createLists>;

/** The lists that know which period a missed read left open. */
export type RowList = keyof StoreLists;

/** The lists of the kinds an entry can be of. */
const ENTRY_LISTS = [
  "boluses",
  "carbIntakes",
  "bgChecks",
  "notes",
  "deviceEvents",
  "basalInjections",
] as const satisfies RowList[];

/** The list a native record broadcast lands in, by its `recordType`; the store holds no other. */
const RECORD_TYPE_LISTS: Partial<Record<string, Exclude<keyof StoreLists, "glucose">>> = {
  bolus: "boluses",
  carbIntake: "carbIntakes",
  bgCheck: "bgChecks",
  note: "notes",
  deviceEvent: "deviceEvents",
  basalInjection: "basalInjections",
};

/** The native records the summary's IOB, COB, basal and loop status come from. */
const STATUS_RECORD_TYPES: readonly string[] = [
  "bolus",
  "carbIntake",
  "tempBasal",
  "basalInjection",
  "apsSnapshot",
  "pumpSnapshot",
  "stateSpan",
];

type NotificationChange = (list: InAppNotificationDto[]) => InAppNotificationDto[];

/** What the CGM sensor last reported of itself. Each value has its own time, null when unknown. */
export interface SensorReadings {
  transmitterBatteryPercent: number | null;
  transmitterBatteryMills: number | null;
  /** The life left as the sensor counts it, not what the recorded sensor starts say. */
  lifeLeftMinutes: number | null;
  lifeLeftMills: number | null;
}

/** The reads the store keeps the outcome of itself. */
type StoreRead = Exclude<ReadList, keyof StoreLists>;

type TherapyState = Awaited<
  ReturnType<ReturnType<typeof currentTherapyStateClient>["getCurrentTherapyState"]>
>;

const without =
  (id: string | undefined): NotificationChange =>
  (list) =>
    list.filter((n) => n.id !== id);

/** Marks the unread notifications `mark` names, with the read time it gives each. */
const withMark =
  (mark: ReadonlyMap<string | undefined, string>): NotificationChange =>
  (list) =>
    list.map((n) => (!n.readAt && mark.has(n.id) ? { ...n, readAt: mark.get(n.id) } : n));

// Module-level singleton instance
let singletonStore: RealtimeStore | null = null;

export class RealtimeStore {
  private websocketClient!: WebSocketClient;
  private _initStarted = false;

  /**
   * Storage creates can arrive as hundreds of individual Socket.IO messages during connector
   * catch-up. Applying each one immediately replaces and sorts the full entries array, which also
   * recomputes every chart derived from it. Buffer a short burst and commit it as one reactive
   * update.
   */
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- batch buffer; the flush commits it to $state as one update
  private pendingEntryCreates = new Map<string, Entry>();
  private entryCreateFlushTimeout: ReturnType<typeof setTimeout> | null = null;
  private pendingRemovals: Record<string, InAppNotificationDto> = {};
  /** The marks the server has not confirmed: the read time each gave, by notification id. */
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- bookkeeping, nothing renders from it
  private pendingMarks = new Set<ReadonlyMap<string | undefined, string>>();
  /** For each read of the notifications that is out, what changed in the list since it was asked. */
  // eslint-disable-next-line svelte/prefer-svelte-reactivity -- bookkeeping, nothing renders from it
  private notificationChanges = new Set<NotificationChange[]>();
  private notificationReads = 0;
  private notificationsAnswered = 0;
  /**
   * Whether the latest read of the notifications failed, so the list may lack one, or a pushed one
   * its actions.
   */
  private notificationsOwed = false;
  /**
   * Ids the server has archived, newest last. A broadcast that crosses the archive on the wire
   * (mark all read sends an update for every notification it touched) must not list one again.
   */
  private archivedIds: string[] = [];
  private static readonly ENTRY_CREATE_BATCH_MS = 100;

  /** Pending read of the readings after a delete that names none of them. */
  private bulkDeleteReadTimer: ReturnType<typeof setTimeout> | null = null;
  private static readonly BULK_DELETE_READ_MS = 1_000;

  /**
   * Pending read after the bridge has the API back. Every open page is told at once, just after the
   * API started, so each waits a random part of the spread.
   */
  private relayReadTimer: ReturnType<typeof setTimeout> | null = null;
  private static readonly RELAY_READ_SPREAD_MS = 3_000;

  /**
   * True once every starting read is applied, not only the current reading ({@link
   * currentReadingLoaded}).
   */
  isReady = $state(false);

  /**
   * The reader's granted scopes, for the text of a notification raised on this device. The
   * authenticated layout sets it on each mount, since the store outlives a layout.
   */
  grantedScopes: () => readonly string[] | undefined = () => undefined;

  /**
   * Whether the reader may see live data. For any other the layout does not run the store, so a
   * first read may never land. The authenticated layout sets it on each mount, on the server too.
   */
  readsLiveData: () => boolean = () => false;

  /**
   * Whether the reader sees the last 24 hours only. The API sends such a reader new readings, but
   * no care record and no edit or delete of a reading. The authenticated layout sets it as
   * {@link readsLiveData}.
   */
  limitedToOneDay: () => boolean = () => false;

  /** Whether reads, not events, tell this page of changes, so that a read finds nothing missed. */
  private get learnsByReading(): boolean {
    return (
      this.config.shareHost === true ||
      this.limitedToOneDay() ||
      this.connectionStatus === "unauthorized"
    );
  }

  private readonly lists = createLists();

  /**
   * Whether the latest read of each other list failed, with no entry until it answers. A failed
   * read leaves the list empty, which a page must not draw as "none": it asks {@link readFailed}.
   */
  private failed = $state<Partial<Record<StoreRead, boolean>>>({});

  /** True when any of these lists lacks what a failed read missed. */
  readFailed(...lists: ReadList[]): boolean {
    const held: Partial<Record<ReadList, { readonly failed: boolean }>> = this.lists;
    const others: Partial<Record<ReadList, boolean>> = this.failed;
    return lists.some(
      (list) =>
        (held[list]?.failed ?? others[list]) ||
        (list === "trackers" &&
          this.trackerAccess === "failed" &&
          this.trackerDefinitions.length === 0)
    );
  }

  /**
   * Whether the server lets the reader see trackers. The tracker lists do not say: they are empty
   * for a reader who may not. A failure leaves an earlier answer.
   */
  private trackerAccess = $state<"pending" | "failed" | "allowed" | "withheld">("pending");

  /**
   * True when the server says the reader may not see this list, so that it is empty whether or not
   * there are rows. The server's answer decides it, never the reader's scopes: its refusal of the
   * list, or for glucose what it told the layout, as this store then does not run ({@link
   * readsLiveData}).
   */
  readRefused(list: RowList | "trackers"): boolean {
    if (list === "trackers") return this.trackerAccess === "withheld";
    if (list === "glucose" && !this.readsLiveData()) return true;
    return this.lists[list].refused;
  }

  /**
   * True while any of these lists still waits for its first read, so a page must not draw it as
   * "none". False for a reader the store does not run for.
   */
  awaitsFirstRead(...lists: ReadList[]): boolean {
    if (!this.readsLiveData()) return false;
    return lists.some((list) =>
      list === "glucose" || list === "therapyState"
        ? !this.currentReadingLoaded
        : !this.isReady || (list === "trackers" && this.trackerAccess === "pending")
    );
  }

  /**
   * Whether a missed read can hide a row of these lists later than `sinceMs`. A total of the rows
   * from then on is then not known, nor is the row at `sinceMs` known to be the last one. False
   * says nothing of the rows before `sinceMs`: a list may still have a gap ({@link readFailed}).
   */
  lacksRowsSince(sinceMs: number, ...lists: RowList[]): boolean {
    return lists.some((list) => {
      const { gap } = this.lists[list];
      return gap !== null && gap.toMs > sinceMs;
    });
  }

  /** The period the held readings may lack some of, null when they are whole. */
  get glucoseGap(): ReadGap | null {
    return this.lists.glucose.gap;
  }

  private markLoaded(list: StoreRead): void {
    this.failed[list] = false;
  }

  /** A read that fails after something answered the list does not undo the answer. */
  private markFailed(list: StoreRead): void {
    this.failed[list] ??= true;
  }

  /**
   * Reads the notifications and returns what holds the answer, so a caller picks when it lands. The
   * answer takes the place of the list, so one that was created, changed or archived with no event
   * shows. What changed here while the read was out is applied again on top.
   */
  private async readNotifications(): Promise<() => void> {
    const nth = ++this.notificationReads;
    const since: NotificationChange[] = [];
    this.notificationChanges.add(since);
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this read; nothing renders from it
    const known = new Set([
      ...this.inAppNotifications.map((n) => n.id),
      ...Object.keys(this.pendingRemovals),
    ]);
    const served = await answerOf<InAppNotificationDto[] | "refused">(
      "notifications",
      notificationsClient().getNotifications(),
      "refused"
    );
    return () => {
      this.notificationChanges.delete(since);
      if (nth < this.notificationsAnswered) return;
      if (served === null) {
        this.notificationsOwed = true;
        this.markFailed("notifications");
        return;
      }
      this.notificationsAnswered = nth;
      this.notificationsOwed = false;
      // A reader who may not have any holds none; a session that ends later keeps what it shows.
      if (served !== "refused") this.holdServedNotifications(served, since, known);
      this.markLoaded("notifications");
    };
  }

  /**
   * Reads the current therapy state and returns what holds the answer. A share host may not read
   * it, so its callers keep it off one.
   */
  private async readTherapyState(): Promise<() => void> {
    const answer = await answerOf<{ state: TherapyState | null }>(
      "current therapy state",
      currentTherapyStateClient()
        .getCurrentTherapyState()
        .then((state) => ({ state })),
      // Stryker disable next-line ObjectLiteral: a refusal and a null state both read as no values
      { state: null }
    );
    return () => {
      if (answer === null) return this.markFailed("therapyState");
      this.currentReservoir = answer.state?.reservoir ?? null;
      this.currentLinkBatteryVoltage = answer.state?.linkBatteryVoltage ?? null;
      this.reservoirMills = answer.state?.reservoirMills ?? null;
      this.pumpValuesMills = answer.state?.pumpValuesMills ?? null;
      this.sensorReadings = {
        transmitterBatteryPercent: answer.state?.transmitterBatteryPercent ?? null,
        transmitterBatteryMills: answer.state?.transmitterBatteryMills ?? null,
        lifeLeftMinutes: answer.state?.sensorLifeLeftMinutes ?? null,
        lifeLeftMills: answer.state?.sensorLifeLeftMills ?? null,
      };
      this.chartThresholds = answer.state?.thresholds ?? null;
      this.markLoaded("therapyState");
    };
  }

  /** True once the starting readings and therapy state are applied; ahead of {@link isReady}. */
  currentReadingLoaded = $state(false);

  /** Current time state (updated every second) */
  now = $state(Date.now());
  private timeInterval: ReturnType<typeof setTimeout> | null = null;
  /** When the clock was last looked at; null while the ticker does not run. */
  private tickedAt: number | null = null;
  /** A longer time between two looks at the clock is a sleep, not a busy page. */
  private static readonly SLEEP_JUMP_MS = 10_000;

  /** When any realtime event last arrived; drives the stale check. */
  private lastEventReceived = Date.now();

  /** Track if sync/backfill is in progress (public for UI feedback) */
  isSyncing = $state(false);

  /** Live sync progress by connector ID (from SignalR sync progress events) */
  syncProgressByConnector = $state<Record<string, SyncProgressEvent>>({});

  /** How long a completed/failed sync stays on screen before the entry is dropped. */
  private static readonly TERMINAL_SYNC_PROGRESS_LINGER_MS = 2_000;

  /** Bound event handlers for cleanup */
  private handleVisibilityChange: (() => void) | null = null;
  private handleWindowFocus: (() => void) | null = null;

  /** Background polling interval when tab is hidden */
  private backgroundPollInterval: ReturnType<typeof setInterval> | null = null;
  private static readonly BACKGROUND_POLL_MS = 30_000; // 30s — browsers throttle setInterval to ~60s in hidden tabs, so aim for ~1 poll per minute worst-case

  /**
   * Whether the user has been told the connection is down, so the recovery notice only appears if
   * there was a loss to recover from.
   */
  private announcedDisconnect = $state(false);
  private disconnectNoticeTimer: ReturnType<typeof setTimeout> | null = null;
  /**
   * Socket.io disconnects on transport churn and page teardown, so wait to see whether the loss is
   * real before interrupting the user.
   */
  private static readonly DISCONNECT_NOTICE_DELAY_MS = 10_000;

  /**
   * Foreground safety-net poll: runs while the tab is visible to recover from a silently-stalled
   * ("zombie") socket the browser still believes is connected.
   */
  private foregroundPollInterval: ReturnType<typeof setInterval> | null = null;
  private static readonly FOREGROUND_POLL_MS = 60_000; // re-check staleness every 60s while visible
  private static readonly DATA_STALE_MS = 5 * 60_000;
  /**
   * On a page that {@link learnsByReading}, one foreground read in this many is whole: only that one
   * finds a row stored late, edited or deleted.
   */
  private static readonly WHOLE_READ_EVERY = 5;
  private partialReads = 0;
  /** When the page was last hidden; null while it is visible. */
  private hiddenSince: number | null = null;

  /**
   * Pending backfill for a list a failed read left with a gap. The delay doubles while a gap stays
   * open, so an API that keeps failing is asked ever less often.
   */
  private gapReadTimer: ReturnType<typeof setTimeout> | null = null;
  private gapReads = 0;
  private static readonly GAP_READ_MS = 30_000;
  private static readonly GAP_READ_MAX_MS = 5 * 60_000;

  /** Pending refetch of the records the backend derives from devicestatus. */
  private decompositionRefreshTimer: ReturnType<typeof setTimeout> | null = null;
  private static readonly DECOMPOSITION_REFRESH_MS = 3_000;
  private static readonly ARCHIVED_IDS_KEPT = 200;

  /** Whether the socket connected once already, so a connect is a reconnection. */
  private connectedBefore = false;

  /** Pending refetch of the legacy fallbacks after device events arrived. */
  private legacyFallbacksRefreshTimer: ReturnType<typeof setTimeout> | null = null;

  get entries(): Entry[] {
    return this.lists.glucose.rows;
  }
  set entries(rows: Entry[]) {
    this.lists.glucose.rows = rows;
  }

  /** Reactive state using Svelte 5 runes - using $state.raw for arrays to avoid deep proxy issues */
  deviceStatuses = $state.raw<DeviceStatus[]>([]);
  trackerInstances = $state.raw<TrackerInstanceDto[]>([]);
  /** Bumped when a realtime tracker event changes what the history lists. */
  trackerHistoryRevision = $state(0);
  /** Bumped when a realtime tracker event changes what the active trackers list. */
  trackerActiveRevision = $state(0);
  trackerDefinitions = $state.raw<TrackerDefinitionDto[]>([]);
  /** The legacy consumable ages no tracker covers; empty for a reader the server shows none. */
  legacyFallbacks = $state.raw<LegacyFallbackDto[]>([]);
  /** The legacy consumables trackers cover, with the definitions covering each. */
  legacyCoverage = $state.raw<LegacyCoverageDto[]>([]);
  inAppNotifications = $state.raw<InAppNotificationDto[]>([]);

  /**
   * Bumped on every legacy treatments event, which the store does not otherwise apply, and on every
   * native record event or backfill that changes a record, whose in-place update leaves the record
   * arrays' length and ends unchanged. A loop snapshot event, a reconnection, a relay that came
   * back and a delete of too many readings to name bump it too.
   */
  treatmentRevision = $state(0);

  /**
   * Bumped when a reading was edited or deleted, also by an event for one the store does not hold:
   * a chart can draw more readings than the store has. A new reading does not bump it.
   */
  glucoseRevision = $state(0);

  /**
   * Bumped when a record behind the summary's IOB, COB, basal or loop status changed, or may have
   * while the socket was down or the bridge had no API.
   */
  statusRevision = $state(0);

  /**
   * The writing form calls this for its own v4 writes. Their record broadcast does not reach a
   * session whose socket is down or whose history is clamped, so the writer's own chart would
   * otherwise wait for a backfill.
   */
  noteTreatmentWrite(): void {
    this.treatmentRevision++;
    this.statusRevision++;
  }

  /** V4 record types — used by dashboard and entry components */
  get boluses(): Bolus[] {
    return this.lists.boluses.rows;
  }
  set boluses(rows: Bolus[]) {
    this.lists.boluses.rows = rows;
  }
  get carbIntakes(): CarbIntake[] {
    return this.lists.carbIntakes.rows;
  }
  set carbIntakes(rows: CarbIntake[]) {
    this.lists.carbIntakes.rows = rows;
  }
  get bgChecks(): BGCheck[] {
    return this.lists.bgChecks.rows;
  }
  set bgChecks(rows: BGCheck[]) {
    this.lists.bgChecks.rows = rows;
  }
  get notes(): Note[] {
    return this.lists.notes.rows;
  }
  set notes(rows: Note[]) {
    this.lists.notes.rows = rows;
  }
  get deviceEvents(): DeviceEvent[] {
    return this.lists.deviceEvents.rows;
  }
  set deviceEvents(rows: DeviceEvent[]) {
    this.lists.deviceEvents.rows = rows;
  }
  get basalInjections(): BasalInjection[] {
    return this.lists.basalInjections.rows;
  }
  set basalInjections(rows: BasalInjection[]) {
    this.lists.basalInjections.rows = rows;
  }

  /**
   * Latest pump reservoir (units), null when the pump reports no numeric level or the read of the
   * therapy state failed ({@link readFailed}). A pill with a null value is hidden, not drawn as
   * "none": a failed read must not claim the pump reported nothing. The link battery voltage and
   * the chart thresholds are null in the same cases.
   */
  currentReservoir = $state<number | null>(null);

  /** Latest battery voltage of the uploader's link to the pump, null when none is reported. */
  currentLinkBatteryVoltage = $state<number | null>(null);

  /**
   * When the reservoir was true, null when that is not known. It stays held while the pump is
   * silent.
   */
  reservoirMills = $state<number | null>(null);

  /** When the link battery was true, as {@link reservoirMills}. */
  pumpValuesMills = $state<number | null>(null);

  /**
   * The sensor's last readings, held while it is silent; undefined until the therapy state's first
   * load.
   */
  sensorReadings = $state.raw<SensorReadings | undefined>(undefined);

  /** Glucose thresholds in force now, from the current therapy state; null until its first load. */
  chartThresholds = $state.raw<ChartThresholdsDto | null>(null);

  /** Connection state (with safe initialization) */
  connectionStatus = $derived(this.websocketClient?.connectionStatus || "idle");
  isConnected = $derived(this.websocketClient?.isConnected || false);
  connectionError = $derived(this.websocketClient?.lastError || null);
  /**
   * The user-facing "Connection Error": latched only once the socket has stayed in an error status
   * for `DISCONNECT_NOTICE_DELAY_MS` while the page is visible, so a background-tab suspension
   * never presents as an outage. A definitive denial ends it: that session is shown as not live,
   * not failed.
   */
  connectionUnavailable = $derived(
    this.announcedDisconnect &&
      this.connectionStatus !== "connected" &&
      this.connectionStatus !== "unauthorized"
  );
  /** The one connection state every indicator renders. */
  connectionPresentation = $derived(
    presentConnection(this.connectionStatus, this.connectionUnavailable)
  );
  connectionStats = $derived(
    this.websocketClient?.stats || {
      connectedClients: 0,
      uptime: 0,
      serverPort: 0,
      messageCount: 0,
      reconnectCount: 0,
    }
  );

  /**
   * Meter and calibration entries share the entries collection, but the current reading and its
   * trend are the CGM's, matching the summary's `current` on `mills`.
   */
  private sensorReadingsNewestFirst = $derived(
    newestFirst(
      this.entries.filter((e) => e.type === "sgv"),
      entryRecordId
    )
  );

  /**
   * The reading the server rendered the document with, current only until the store's own first
   * read is applied: after that a reading the store does not hold was deleted. Kept out of
   * {@link entries}, which only the store's reads and the socket fill.
   */
  firstReading = $state.raw<FirstReading | null>(null);

  /** The summary the server rendered the document with; its values carry the time they hold until. */
  firstSummary = $state.raw<V4SummaryResponse | null>(null);

  /** A derived of its own, so a change of an older entry gives {@link currentEntry} no new object. */
  private newestReading = $derived(this.sensorReadingsNewestFirst.at(0));

  /** The newest readings as one key, which changes when one arrives among them. */
  readonly newestReadings = $derived(
    this.sensorReadingsNewestFirst.slice(0, RECENT_READINGS).map(readingKey).join()
  );

  /**
   * The primary CGM's reading while the server holds it as the current one, although another CGM
   * can have a newer one. `keepSummaryFresh` writes it.
   */
  heldReading = $state.raw<HeldReading | null>(null);

  /**
   * {@link heldReading} as the store has it, until its time is over. The store can lack it: the
   * CGM's newest reading can be a copy that deduplication hides.
   */
  private heldEntry = $derived.by((): Entry | FirstReading | undefined => {
    const { heldReading, newestReading } = this;
    if (!heldReading || !newestReading || serverTime(this.now) > heldReading.heldUntil)
      return undefined;
    const key = readingKey(heldReading);
    return this.sensorReadingsNewestFirst.find((e) => readingKey(e) === key) ?? heldReading;
  });

  /**
   * The newest reading, or the primary CGM's while the server holds it. The store's copy of the
   * document's reading keeps what the server said of it, since the summary can already describe a
   * later reading the store does not hold yet.
   */
  currentEntry = $derived.by((): (Entry & Partial<Pick<FirstReading, "served">>) | null => {
    const newest = this.heldEntry ?? this.newestReading;
    if (!newest) return this.currentReadingLoaded ? null : this.firstReading;
    const { firstReading } = this;
    return firstReading && readingKey(newest) === readingKey(firstReading)
      ? { ...newest, served: firstReading.served }
      : newest;
  });

  demoMode = $derived(this.entries.some((e) => e.data_source === "demo-service"));

  /** Current glucose values */
  currentBG = $derived(this.currentEntry?.sgv ?? this.currentEntry?.mgdl ?? 0);

  /**
   * Trend direction exactly as the reading carried it, empty when it carried none. Consumers render
   * the unknown state; substituting a drawable direction here would report a trend the CGM never
   * sent.
   */
  direction = $derived(this.currentEntry?.direction ?? "");

  /** When the current reading was taken; null when there is none, or it carries no time. */
  lastUpdated = $derived(this.currentEntry?.mills || null);

  /** Human readable time since {@link lastUpdated}, empty when that is not known. */
  timeSinceReading = $derived(relativeAge(this.lastUpdated, { now: serverTime(this.now) }));

  /**
   * `now` at minute resolution, so windows cut from it re-evaluate once a minute rather than every
   * tick.
   */
  nowMinute = $derived(Math.floor(this.now / 60_000) * 60_000);

  /** The v4 entries of every kind from the last day. */
  recentEntries = $derived.by((): EntryRecord[] => {
    const oneDayAgo = this.nowMinute - 24 * 60 * 60 * 1000;
    return mergeEntryRecords({
      boluses: this.boluses.filter((b) => (b.mills ?? 0) > oneDayAgo),
      carbIntakes: this.carbIntakes.filter((c) => (c.mills ?? 0) > oneDayAgo),
      bgChecks: this.bgChecks.filter((b) => (b.mills ?? 0) > oneDayAgo),
      notes: this.notes.filter((n) => (n.mills ?? 0) > oneDayAgo),
      deviceEvents: this.deviceEvents.filter((d) => (d.mills ?? 0) > oneDayAgo),
      basalInjections: this.basalInjections.filter((i) => (i.mills ?? 0) > oneDayAgo),
    });
  });

  /** Active tracker notifications (warn level and above) */
  trackerNotifications = $derived.by(() => {
    return this.trackerInstances
      .map((instance) => {
        const step = reachedStep(instance, this.now);
        const level = loudLevel(step?.urgency);
        if (!step || level === "none" || level === "info") return null;

        const age = instance.startedAt
          ? (this.now - (toDate(instance.startedAt)?.getTime() ?? this.now)) / (1000 * 60 * 60)
          : (instance.ageHours ?? 0);
        return {
          ...instance,
          level,
          reachedDescription: step.description,
          ageHours: age,
        };
      })
      .filter(
        (
          n
        ): n is TrackerInstanceDto & {
          level: "warn" | "hazard" | "urgent";
          reachedDescription: string | undefined;
          ageHours: number;
        } => n !== null
      );
  });

  constructor(private readonly config: WebSocketConfig) {
    this.websocketClient = new WebSocketClient(config);
    this.setupEventHandlers();
  }

  /**
   * Disposes the effect root the store's deriveds belong to; null for a store built outside
   * {@link owned}.
   */
  private releaseReactivity: (() => void) | null = null;

  /**
   * A store whose deriveds belong to an effect root of its own, released by {@link destroy}. Built
   * in a component instead, they would belong to that component's effect, and a later component
   * reusing the store after that one is destroyed (as the app mounted again after a failed
   * hydration does) would read every derived at the value it last held.
   */
  static owned(config: WebSocketConfig): RealtimeStore {
    let store: RealtimeStore | undefined;
    const release = $effect.root(() => {
      store = untrack(() => new RealtimeStore(config));
    });
    // A server render never runs an effect root's function, and its deriveds track nothing.
    if (!store) return new RealtimeStore(config);
    store.releaseReactivity = release;
    return store;
  }

  /** Initialize WebSocket connection - data will be populated via real-time events */
  async initialize(): Promise<void> {
    if (this._initStarted) {
      return;
    }
    this._initStarted = true;

    // Start time ticker and visibility change listener
    if (typeof window !== "undefined") {
      this.tickedAt = Date.now();
      this.timeInterval = setInterval(() => this.tick(), 1000);

      // Foreground safety net: while visible the dashboard relies solely on the realtime
      // socket. A silently-stalled socket (still "connected" but not delivering) otherwise
      // only recovers on refocus/reload. Re-check periodically; backfill once data is stale.
      this.foregroundPollInterval = setInterval(() => {
        if (document.visibilityState !== "visible") return;
        if (this.learnsByReading) {
          const whole = ++this.partialReads >= RealtimeStore.WHOLE_READ_EVERY;
          void this.performBackfillIfNeeded(true, whole);
        } else if (this.isDataStale()) {
          void this.performBackfillIfNeeded(true);
        }
      }, RealtimeStore.FOREGROUND_POLL_MS);

      // Add visibility change listener for sleep/wake detection (tab switching)
      this.handleVisibilityChange = () => {
        if (document.visibilityState === "visible") {
          // Snap now immediately so time-since displays don't lag
          this.tick();
          this.loseFeed();
          this.stopBackgroundPolling();
          this.clearDisconnectNotice();
          this.websocketClient.ensureConnected();
          if (!this.websocketClient.isConnected) this.scheduleDisconnectNotice();
          console.log("[RealtimeStore] Page became visible, backfilling missed data...");
          // Always backfill on return — timers are unreliable in hidden tabs
          // so we can't trust lastEventReceived to be meaningful
          const hiddenMs = this.hiddenSince === null ? 0 : this.now - this.hiddenSince;
          this.hiddenSince = null;
          this.performBackfillIfNeeded(true, hiddenMs > RealtimeStore.DATA_STALE_MS);
          void this.refreshTrackers();
          void this.refreshNotifications();
        } else {
          this.enterBackground();
        }
      };
      document.addEventListener("visibilitychange", this.handleVisibilityChange);
      // A tab opened in the background gets no event for it.
      if (document.visibilityState !== "visible") this.enterBackground();

      // Add window focus listener for app switching (browser stays visible but loses focus)
      this.handleWindowFocus = () => {
        this.tick();
        console.log("[RealtimeStore] Window focused, checking for backfill...");
        this.performBackfillIfNeeded();
      };
      window.addEventListener("focus", this.handleWindowFocus);
    }

    // Skip if WebSocket URL is not available (SSR scenario)
    if (!this.websocketClient.hasValidUrl()) {
      releaseInitialReads();
      return;
    }

    try {
      const now = initialReadsClock(initialReadsStash(), Date.now());
      const currentReading = Promise.all([
        this.lists.glucose.read(now),
        this.config.shareHost ? Promise.resolve(null) : this.readTherapyState(),
      ]);
      void this.readLegacyFallbacks();
      const rest = Promise.all([
        answerOf("tracker definitions", trackersClient().getDefinitions(), []),
        answerOf("active trackers", trackersClient().getActiveInstances(), []),
        this.readNotifications(),
        Promise.all(ENTRY_LISTS.map((list) => this.lists[list].read(now))),
      ]);
      this.websocketClient.prefetchTicket();
      releaseInitialReads();

      const [landGlucose, landTherapyState] = await currentReading;
      // Defer state updates to a microtask to completely break out of the
      // current reactive cycle. This prevents effect_update_depth_exceeded errors
      // when components with PersistedState dependencies are also initializing.
      queueMicrotask(() => {
        landGlucose();
        landTherapyState?.();
        this.currentReadingLoaded = true;
      });

      const [trackerDefs, trackerActive, landNotifications, landings] = await rest;
      await new Promise<void>((resolve) => afterNextPaint(resolve));

      // An empty list is an answer (no trackers, or none running); only a failed read keeps state.
      if (trackerDefs) {
        this.trackerDefinitions = trackerDefs;
      }
      if (trackerActive) {
        this.trackerInstances = trackerActive;
      }
      if (!trackerDefs || !trackerActive) this.markFailed("trackers");
      landNotifications();
      for (const land of landings) land();
      this.isReady = true;
    } catch (error) {
      console.error("Failed to fetch historical data:", error);
      toast.error("Failed to load historical data");
      // Still mark as ready to unblock UI
      for (const list of Object.values(this.lists)) list.failUnread();
      for (const list of ["notifications", "trackers", "therapyState"] as const) {
        this.markFailed(list);
      }
      if (this.trackerAccess === "pending") this.trackerAccess = "failed";
      this.currentReadingLoaded = true;
      this.isReady = true;
    }

    this.scheduleGapRead();

    // Connect to WebSocket bridge
    this.websocketClient.connect();
  }

  private enterBackground(): void {
    this.hiddenSince ??= Date.now();
    this.loseFeed();
    this.clearDisconnectNotice();
    console.log("[RealtimeStore] Page hidden, starting background polling...");
    this.startBackgroundPolling();
  }

  /** Setup WebSocket event handlers */
  private setupEventHandlers(): void {
    this.websocketClient.on("connect", () => {
      this.clearDisconnectNotice();
      // Connecting on page load is expected and needs no announcement; only
      // report a recovery from a loss the user was actually told about.
      if (this.announcedDisconnect) {
        toast.success("Reconnected to real-time data");
      }
      this.announcedDisconnect = false;
      // Always force backfill on reconnection — any disconnection may have
      // caused missed data, even if the gap was under 5 minutes. A first connect that came
      // long after the starting reads missed as much as a reconnection.
      const missed = this.connectedBefore || this.isDataStale();
      if (missed) this.readMissed();
      else void this.performBackfillIfNeeded(true);
      if (missed || this.notificationsOwed) void this.refreshNotifications();
      // The first connect follows the starting reads; a later one may have missed tracker events.
      if (this.connectedBefore) void this.refreshTrackers();
      this.connectedBefore = true;
    });

    this.websocketClient.on("disconnect", () => {
      this.loseFeed();
      this.scheduleDisconnectNotice();
    });

    this.websocketClient.on("relay_returned", () => {
      this.loseFeed();
      this.relayReadTimer ??= setTimeout(() => {
        this.relayReadTimer = null;
        this.readMissed();
        void this.refreshTrackers();
        void this.refreshNotifications();
      }, Math.random() * RealtimeStore.RELAY_READ_SPREAD_MS);
    });

    this.websocketClient.on("connect_error", () => {
      this.scheduleDisconnectNotice();
    });

    this.websocketClient.on("dataUpdate", (event: DataUpdateEvent) => {
      this.handleDataUpdate(event);
    });

    this.websocketClient.on("create", (event: StorageEvent) => {
      this.handleCreate(event);
    });

    this.websocketClient.on("update", (event: StorageEvent) => {
      this.handleUpdate(event);
    });

    this.websocketClient.on("delete", (event: StorageEvent) => {
      this.handleDelete(event);
    });

    this.websocketClient.on("announcement", (event: AnnouncementEvent) => {
      this.handleAnnouncement(event);
    });

    this.websocketClient.on("alarm", (event: AlarmEvent) => {
      this.handleAlarm(event);
    });

    this.websocketClient.on("clear_alarm", () => {
      this.handleClearAlarm();
    });

    this.websocketClient.on("trackerUpdate", (event: TrackerUpdateEvent) => {
      this.handleTrackerUpdate(event);
    });

    this.websocketClient.on("trackerDefinitionUpdate", (_event: TrackerDefinitionUpdateEvent) => {
      void this.refreshTrackers();
    });

    // In-app notification events
    this.websocketClient.on("notificationCreated", (notification: InAppNotificationDto) => {
      this.handleNotificationCreated(notification);
    });

    this.websocketClient.on("notificationArchived", (notification: InAppNotificationDto) => {
      this.handleNotificationArchived(notification);
    });

    this.websocketClient.on("notificationUpdated", (notification: InAppNotificationDto) => {
      this.handleNotificationUpdated(notification);
    });

    this.websocketClient.on("syncProgress", (event: SyncProgressEvent) => {
      this.syncProgressByConnector = {
        ...this.syncProgressByConnector,
        [event.connectorId]: event,
      };
      if (event.phase === SyncPhase.Syncing) return;

      // Show the completed/failed state briefly, then clear — unless a new run for the same
      // connector has already replaced it.
      setTimeout(() => {
        if (this.syncProgressByConnector[event.connectorId] !== event) return;
        const { [event.connectorId]: _, ...rest } = this.syncProgressByConnector;
        this.syncProgressByConnector = rest;
      }, RealtimeStore.TERMINAL_SYNC_PROGRESS_LINGER_MS);
    });
  }

  /** Handle real-time data updates */
  private handleDataUpdate(event: DataUpdateEvent): void {
    if (!Array.isArray(event.data)) return;

    this.markEventReceived();

    this.lists.glucose.add(event.data);
  }

  /** Apply a native record broadcast to the list its `recordType` names. */
  private handleRecordEvent(action: StorageAction, event: StorageEvent): void {
    const { recordType } = event;
    if (!recordType) return;
    if (STATUS_RECORD_TYPES.includes(recordType)) this.statusRevision++;
    // The charts draw what a snapshot reports, and no list holds one.
    if (recordType === "apsSnapshot" || recordType === "pumpSnapshot") this.treatmentRevision++;
    if (recordType === "pumpSnapshot") this.scheduleDecompositionRefresh();
    const list = RECORD_TYPE_LISTS[recordType];
    if (!list) return;
    if (this.lists[list].apply(action, event)) this.treatmentRevision++;
    if (list === "deviceEvents") this.scheduleLegacyFallbacksRefresh();
  }

  /** Handle storage create events */
  private handleCreate(event: StorageEvent): void {
    this.markEventReceived();
    if (event.recordType) {
      this.handleRecordEvent("create", event);
      return;
    }

    const { colName, doc } = event;
    if (colName === "treatments") this.treatmentRevision++;

    if (colName === "entries" && this.isEntry(doc)) {
      this.queueEntryCreate(doc);
    } else if (colName === "devicestatus" && this.isDeviceStatus(doc)) {
      const exists = this.deviceStatuses.some((ds) => ds._id === doc._id);

      if (!exists) {
        this.deviceStatuses = newestCapped([doc, ...this.deviceStatuses], DEVICE_STATUS_CAP);
      }

      this.scheduleDecompositionRefresh();
    }
  }

  private queueEntryCreate(entry: Entry): void {
    // A later event with the same identity wins. This also makes an update that
    // arrives before the batch flush replace the pending create cleanly.
    this.pendingEntryCreates.set(entryIdentity(entry), entry);
    if (this.entryCreateFlushTimeout !== null) {
      clearTimeout(this.entryCreateFlushTimeout);
    }

    this.entryCreateFlushTimeout = setTimeout(
      () => this.flushPendingEntryCreates(),
      RealtimeStore.ENTRY_CREATE_BATCH_MS
    );
  }

  private flushPendingEntryCreates(): void {
    if (this.entryCreateFlushTimeout !== null) clearTimeout(this.entryCreateFlushTimeout);
    this.entryCreateFlushTimeout = null;
    if (this.pendingEntryCreates.size === 0) return;

    const pending = [...this.pendingEntryCreates.values()];
    this.pendingEntryCreates.clear();

    this.lists.glucose.addCreated(pending);
  }

  /** Handle storage update events */
  private handleUpdate(event: StorageEvent): void {
    if (event.recordType) {
      this.handleRecordEvent("update", event);
      return;
    }

    const { colName, doc } = event;
    if (colName === "treatments") this.treatmentRevision++;

    if (colName === "entries" && this.isEntry(doc)) {
      const before = this.lists.glucose.rows;
      // An update of an entry the list does not hold is a create of it.
      if (!this.lists.glucose.replace(doc)) {
        this.glucoseRevision++;
        this.handleCreate(event);
      } else if (this.lists.glucose.revises(before)) this.glucoseRevision++;
    }
  }

  /** Handle storage delete events */
  private handleDelete(event: StorageEvent): void {
    if (event.recordType) {
      this.handleRecordEvent("delete", event);
      return;
    }

    const { colName, doc } = event;
    if (colName === "treatments") this.treatmentRevision++;

    if (colName === "entries" && event.deletedCount !== undefined) {
      this.scheduleBulkDeleteRead();
    } else if (colName === "entries" && isEntryDocument(doc)) {
      this.pendingEntryCreates.delete(entryIdentity(doc));
      this.lists.glucose.remove(doc);
      this.glucoseRevision++;
    }
  }

  /**
   * One delete can be announced once per glucose table, so a pending read absorbs the burst. The
   * creates that came before the delete leave their batch first: one that landed while the read is
   * in flight would go on top of an answer that says its reading is gone.
   */
  private scheduleBulkDeleteRead(): void {
    this.flushPendingEntryCreates();
    this.lists.glucose.startOver();
    if (this.bulkDeleteReadTimer) return;
    this.bulkDeleteReadTimer = setTimeout(() => {
      this.bulkDeleteReadTimer = null;
      // The chart draws the server's readings under the store's, and reads them again on this.
      this.treatmentRevision++;
      void this.performBackfillIfNeeded(true);
    }, RealtimeStore.BULK_DELETE_READ_MS);
  }

  /** Handle system announcements */
  private handleAnnouncement(event: AnnouncementEvent): void {
    const level = event.level === "warn" ? "warning" : event.level === "error" ? "error" : "info";

    toast[level](event.message, {
      description: event.title !== NightscoutEventType.Announcement ? event.title : undefined,
    });
  }

  /** Handle alarms */
  private handleAlarm(event: AlarmEvent): void {
    const isUrgent = alarmState.urgencyOf(event) === AlarmUrgency.Urgent;
    const toastMethod = isUrgent ? "error" : "warning";

    // Trigger full-screen alarm overlay and sound
    void alarmState.trigger(event);

    // Keep toast as secondary notification
    toast[toastMethod](event.message || "Glucose alarm", {
      description: event.title,
      duration: isUrgent ? 10000 : 5000,
    });
  }

  /** Handle alarm clearing */
  private handleClearAlarm(): void {
    // An all-clear also arrives when the alarm that still sounds is one the overlay never holds.
    if (alarmState.clear()) toast.success("Glucose alarm cleared");
  }

  private trackersStarted = 0;
  private trackersApplied = 0;
  /** Bumped by every realtime tracker event, so a read in flight knows it may be behind. */
  private trackerMutations = 0;
  private legacyFallbacksStarted = 0;
  private legacyFallbacksApplied = 0;

  /**
   * Re-reads the tenant's tracker definitions and running instances together after a definition was
   * created, changed or deleted: an instance carries its definition's name, icon and schedule, and
   * a deleted definition takes its instances with it. The legacy fallbacks, which a new definition
   * can cover, are re-read beside them under their own guard.
   */
  async refreshTrackers(): Promise<void> {
    const fallbacks = this.readLegacyFallbacks();
    await this.readTrackers();
    await fallbacks;
  }

  /**
   * Reads the definitions and running instances and applies them unless a read started later was
   * applied first. A failed read applies nothing and holds back no other read. A realtime tracker
   * event that lands while the read is in flight may be missing from it, so that read is dropped
   * and one fresh read takes its place. Never rejects.
   */
  private async readTrackers(retry = true): Promise<void> {
    const read = ++this.trackersStarted;
    const mutations = this.trackerMutations;
    const refused: [TrackerDefinitionDto[], TrackerInstanceDto[]] = [[], []];
    const answer = await answerOf(
      "trackers",
      Promise.all([trackersClient().getDefinitions(), trackersClient().getActiveInstances()]),
      refused
    );
    if (answer === null) return;
    const [definitions, instances] = answer;
    if (read <= this.trackersApplied) return;
    if (mutations !== this.trackerMutations) {
      if (retry) await this.readTrackers(false);
      return;
    }
    this.trackersApplied = read;
    this.trackerDefinitions = definitions;
    this.trackerInstances = instances;
    this.markLoaded("trackers");
    this.trackerHistoryRevision++;
    this.trackerActiveRevision++;
  }

  /**
   * Reads the legacy fallbacks, and whether the reader may see trackers, and applies them unless a
   * read started later was applied first. A failed read applies nothing and holds back no other
   * read. Never rejects.
   */
  private async readLegacyFallbacks(): Promise<void> {
    const read = ++this.legacyFallbacksStarted;
    let found: LegacyFallbacksDto;
    try {
      found = await trackerLegacyFallbacksClient().getLegacyFallbacks();
    } catch (error) {
      if (!isRefusal(error)) {
        console.error("Failed to read legacy fallbacks:", error);
        if (this.trackerAccess === "pending") this.trackerAccess = "failed";
        return;
      }
      found = { trackersWithheld: true };
    }
    if (read <= this.legacyFallbacksApplied) return;
    this.legacyFallbacksApplied = read;
    this.legacyFallbacks = found.fallbacks ?? [];
    this.legacyCoverage = found.covered ?? [];
    this.trackerAccess = found.trackersWithheld ? "withheld" : "allowed";
  }

  /** A connector sync writes device events in bursts; a pending refresh absorbs the burst. */
  private scheduleLegacyFallbacksRefresh(): void {
    if (this.legacyFallbacksRefreshTimer) return;
    this.legacyFallbacksRefreshTimer = setTimeout(() => {
      this.legacyFallbacksRefreshTimer = null;
      void this.readLegacyFallbacks();
    }, RealtimeStore.DECOMPOSITION_REFRESH_MS);
  }

  /** Handle tracker updates from SignalR */
  private handleTrackerUpdate(event: TrackerUpdateEvent): void {
    const { action, instance } = event;
    this.trackerMutations++;
    if (action !== TrackerRealtimeAction.Update || instance.isActive) this.trackerActiveRevision++;

    switch (action) {
      case TrackerRealtimeAction.Create:
        // Add new instance if not exists
        if (!this.trackerInstances.some((i) => i.id === instance.id)) {
          this.trackerInstances = [instance, ...this.trackerInstances];
          toast.info(`Tracker started: ${instance.definitionName}`);
        }
        // A run of a definition this store does not hold yet (a conversion, or a tracker created
        // and started at once) can arrive before the definition update, and its fallback should
        // not wait for that. A run of a known definition changes no coverage; a device event that
        // restarted it re-reads the fallbacks on its own.
        if (!this.trackerDefinitions.some((d) => d.id === instance.definitionId)) {
          void this.readLegacyFallbacks();
        }
        break;

      case TrackerRealtimeAction.Reopen:
        // A run resumed because the change that replaced it was deleted: no new start to announce.
        if (!this.trackerInstances.some((i) => i.id === instance.id)) {
          this.trackerInstances = [instance, ...this.trackerInstances];
        }
        break;

      case TrackerRealtimeAction.Update:
      case TrackerRealtimeAction.Ack: {
        if (!instance.isActive) this.trackerHistoryRevision++;
        const index = this.trackerInstances.findIndex((i) => i.id === instance.id);
        if (index !== -1) {
          this.trackerInstances = this.trackerInstances.with(index, instance);
        }
        break;
      }

      case TrackerRealtimeAction.Complete:
      case TrackerRealtimeAction.Delete:
        // Remove from active instances
        this.trackerInstances = this.trackerInstances.filter((i) => i.id !== instance.id);
        this.trackerHistoryRevision++;
        if (action === TrackerRealtimeAction.Complete) {
          toast.success(`Tracker completed: ${instance.definitionName}`);
        }
        break;
    }
  }

  private changeNotifications(change: NotificationChange): void {
    for (const since of this.notificationChanges) since.push(change);
    this.inAppNotifications = change(this.inAppNotifications);
  }

  /**
   * Optimistically marks the notifications `match` accepts read, ahead of the server's
   * notificationUpdated broadcast. `settle` records that the server marked them; `restore` undoes
   * it for each one no broadcast has replaced since.
   */
  markNotificationsRead(match: (notification: InAppNotificationDto) => boolean): {
    settle(): void;
    restore(): void;
  } {
    const before = this.inAppNotifications;
    const marked = markedRead(before, match);
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this mark; nothing renders from it
    const mark = new Map(
      marked.flatMap((n, i) => (n !== before[i] && n.readAt ? [[n.id, n.readAt] as const] : []))
    );
    this.pendingMarks.add(mark);
    this.changeNotifications(withMark(mark));
    return {
      settle: () => {
        this.pendingMarks.delete(mark);
        this.changeNotifications(withMark(mark));
      },
      restore: () => {
        this.pendingMarks.delete(mark);
        this.changeNotifications((list) =>
          list.map((n) =>
            n.readAt && mark.get(n.id) === n.readAt ? { ...n, readAt: undefined } : n
          )
        );
      },
    };
  }

  /**
   * Applies a saved bell switch to the listed notifications of `type`. The API has refused the
   * switch for a type that always shows, so it only reaches a type the member can turn off.
   */
  setShownInBell(type: string, shownInBell: boolean): void {
    const apply = (n: InAppNotificationDto) =>
      n.type === type && n.shownInBell !== shownInBell ? { ...n, shownInBell } : n;
    this.changeNotifications((list) => list.map(apply));
    for (const [id, pending] of Object.entries(this.pendingRemovals)) {
      this.pendingRemovals[id] = apply(pending);
    }
  }

  /**
   * Optimistically takes a notification off the list, ahead of the server's notificationArchived
   * broadcast. Until the removal settles, an update broadcast for it does not bring it back.
   * `settle` records the server archived it; `release` ends the wait without that record, for an
   * answer that does not say the notification was archived. `restore` puts it back unless its
   * archive broadcast has arrived since.
   */
  removeNotification(id: string): { settle(): void; release(): void; restore(): void } {
    const removed = this.inAppNotifications.find((n) => n.id === id);
    if (removed) this.pendingRemovals[id] = removed;
    this.changeNotifications(without(id));
    return {
      settle: () => {
        delete this.pendingRemovals[id];
        this.rememberArchived(id);
        this.changeNotifications(without(id));
      },
      release: () => {
        delete this.pendingRemovals[id];
      },
      restore: () => {
        const pending = this.pendingRemovals[id];
        delete this.pendingRemovals[id];
        if (pending) this.addNotification(pending);
      },
    };
  }

  /**
   * Handle new in-app notification from SignalR. A push carries no actions, since one push reaches
   * connections of different credentials; the list serves this one's, so it is read at once.
   */
  private handleNotificationCreated(notification: InAppNotificationDto): void {
    if (notification.id && notification.id in this.pendingRemovals) return;
    this.archivedIds = this.archivedIds.filter((id) => id !== notification.id);
    // A read can list it before its push comes, and only the push raises it.
    raiseAlertNotification(notification, this.grantedScopes());
    if (this.addNotification(notification)) void this.refreshNotifications();
  }

  /**
   * Reads the list the server serves this session, which has the actions a push lacks. Calls while
   * a read is in flight share one more read. A share host has no notifications.
   */
  private readonly refreshNotifications = singleFlightWithRerun(async () => {
    if (this.config.shareHost) return;
    (await this.readNotifications())();
  });

  /**
   * Holds the list the server serves, with `since` and what the server may not have done yet.
   * `known` names what was held when it was asked: only of those does an absence say that it was
   * archived.
   */
  private holdServedNotifications(
    served: InAppNotificationDto[],
    since: readonly NotificationChange[],
    known: ReadonlySet<string | undefined>
  ): void {
    const before = this.inAppNotifications;
    let list = served;
    for (const mark of this.pendingMarks) list = withMark(mark)(list);
    for (const change of since) list = change(list);
    for (const id of Object.keys(this.pendingRemovals)) {
      const pending = served.find((n) => n.id === id);
      if (pending) this.pendingRemovals[id] = pending;
      else if (known.has(id)) delete this.pendingRemovals[id];
      list = without(id)(list);
    }
    this.inAppNotifications = list;
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const ids = new Set(list.map((n) => n.id));
    for (const gone of before) if (!ids.has(gone.id)) closeAlertNotification(gone);
  }

  /** Adds a notification not yet listed; false when it already was. */
  private addNotification(notification: InAppNotificationDto): boolean {
    const listed = this.inAppNotifications.some((n) => n.id === notification.id);
    this.changeNotifications((list) =>
      list.some((n) => n.id === notification.id) ? list : [notification, ...list]
    );
    return !listed;
  }

  /** Handle notification archived from SignalR */
  private handleNotificationArchived(notification: InAppNotificationDto): void {
    if (notification.id) {
      delete this.pendingRemovals[notification.id];
      this.rememberArchived(notification.id);
    }
    this.changeNotifications(without(notification.id));
    closeAlertNotification(notification);
  }

  private rememberArchived(id: string): void {
    this.archivedIds = [...this.archivedIds.filter((archived) => archived !== id), id].slice(
      -RealtimeStore.ARCHIVED_IDS_KEPT
    );
  }

  /** Handle notification updated from SignalR */
  private handleNotificationUpdated(notification: InAppNotificationDto): void {
    if (notification.id && this.archivedIds.includes(notification.id)) return;
    const pending = notification.id ? this.pendingRemovals[notification.id] : undefined;
    if (notification.id && pending) {
      this.pendingRemovals[notification.id] = { ...notification, actions: pending.actions };
      return;
    }
    if (this.inAppNotifications.some((n) => n.id === notification.id)) {
      this.changeNotifications((list) =>
        list.map((n) => (n.id === notification.id ? { ...notification, actions: n.actions } : n))
      );
    } else if (this.addNotification(notification)) {
      void this.refreshNotifications();
    }
  }

  /* Type guards for runtime type checking */
  private isEntry(obj: unknown): obj is Entry {
    return isEntryDocument(obj) && ("sgv" in obj || "mgdl" in obj || "mmol" in obj);
  }

  private isDeviceStatus(obj: unknown): obj is DeviceStatus {
    return isRecord(obj) && ("device" in obj || "loop" in obj || "openaps" in obj || "pump" in obj);
  }

  findEntryById(id: string): EntryRecord | undefined {
    const bolus = this.boluses.find((b) => b.id === id);
    if (bolus) return { kind: "bolus", data: bolus };

    const carb = this.carbIntakes.find((c) => c.id === id);
    if (carb) return { kind: "carbs", data: carb };

    const bg = this.bgChecks.find((b) => b.id === id);
    if (bg) return { kind: "bgCheck", data: bg };

    const note = this.notes.find((n) => n.id === id);
    if (note) return { kind: "note", data: note };

    const de = this.deviceEvents.find((d) => d.id === id);
    if (de) return { kind: "deviceEvent", data: de };

    const injection = this.basalInjections.find((i) => i.id === id);
    if (injection) return { kind: "basalInjection", data: injection };

    return undefined;
  }

  /**
   * Whether {@link findCorrelatedEntries} can answer all of a record's group. A list may lack a part
   * that is over a day old, since an edit of it drops it, and a part that a failed read missed.
   */
  holdsGroupOf({ data: { correlationId, mills = 0 } }: EntryRecord): boolean {
    if (!correlationId) return true;
    return (
      mills > this.now - DAY_MS &&
      !this.awaitsFirstRead(...ENTRY_LISTS) &&
      !this.lacksRowsSince(mills - 1, ...ENTRY_LISTS)
    );
  }

  /**
   * Find all v4 entry records correlated with a given record via correlationId. Excludes the record
   * itself.
   */
  findCorrelatedEntries(record: EntryRecord): EntryRecord[] {
    const corrId = record.data.correlationId;
    if (!corrId) return [];

    const results: EntryRecord[] = [];
    for (const b of this.boluses) {
      if (b.correlationId === corrId && b.id !== record.data.id)
        results.push({ kind: "bolus", data: b });
    }
    for (const c of this.carbIntakes) {
      if (c.correlationId === corrId && c.id !== record.data.id)
        results.push({ kind: "carbs", data: c });
    }
    for (const bg of this.bgChecks) {
      if (bg.correlationId === corrId && bg.id !== record.data.id)
        results.push({ kind: "bgCheck", data: bg });
    }
    for (const n of this.notes) {
      if (n.correlationId === corrId && n.id !== record.data.id)
        results.push({ kind: "note", data: n });
    }
    for (const de of this.deviceEvents) {
      if (de.correlationId === corrId && de.id !== record.data.id)
        results.push({ kind: "deviceEvent", data: de });
    }
    for (const i of this.basalInjections) {
      if (i.correlationId === corrId && i.id !== record.data.id)
        results.push({ kind: "basalInjection", data: i });
    }
    return results;
  }

  /** Manual reconnection */
  reconnect(): void {
    this.websocketClient.disconnect();
    setTimeout(() => {
      this.websocketClient.connect();
    }, 1000);
  }

  private clearDisconnectNotice(): void {
    if (this.disconnectNoticeTimer) {
      clearTimeout(this.disconnectNoticeTimer);
      this.disconnectNoticeTimer = null;
    }
  }

  private scheduleDisconnectNotice(): void {
    if (this.announcedDisconnect || this.disconnectNoticeTimer) return;
    if (typeof document !== "undefined" && document.visibilityState !== "visible") return;
    this.disconnectNoticeTimer = setTimeout(() => {
      this.disconnectNoticeTimer = null;
      if (!isErrorStatus(this.websocketClient.connectionStatus)) return;
      if (typeof document !== "undefined" && document.visibilityState !== "visible") return;
      this.announcedDisconnect = true;
      toast.warning("Real-time data unavailable");
    }, RealtimeStore.DISCONNECT_NOTICE_DELAY_MS);
  }

  /**
   * Stops the connection, timers and listeners. The store keeps its data and may be initialized
   * again; {@link destroy} also releases it.
   */
  stop(): void {
    this.stops++;
    this.clearDisconnectNotice();
    if (this.decompositionRefreshTimer) {
      clearTimeout(this.decompositionRefreshTimer);
      this.decompositionRefreshTimer = null;
    }
    if (this.legacyFallbacksRefreshTimer) {
      clearTimeout(this.legacyFallbacksRefreshTimer);
      this.legacyFallbacksRefreshTimer = null;
    }
    if (this.relayReadTimer) {
      clearTimeout(this.relayReadTimer);
      this.relayReadTimer = null;
    }
    if (this.bulkDeleteReadTimer) {
      clearTimeout(this.bulkDeleteReadTimer);
      this.bulkDeleteReadTimer = null;
    }
    this.clearGapRead();
    if (this.timeInterval) {
      clearInterval(this.timeInterval);
    }
    this.tickedAt = null;
    if (this.foregroundPollInterval) {
      clearInterval(this.foregroundPollInterval);
    }
    this.stopBackgroundPolling();
    if (typeof window !== "undefined") {
      if (this.handleVisibilityChange) {
        document.removeEventListener("visibilitychange", this.handleVisibilityChange);
      }
      if (this.handleWindowFocus) {
        window.removeEventListener("focus", this.handleWindowFocus);
      }
    }
    this.websocketClient.destroy();
    this.websocketClient = new WebSocketClient(this.config);
    this.setupEventHandlers();
    this._initStarted = false;

    if (this.entryCreateFlushTimeout !== null) {
      clearTimeout(this.entryCreateFlushTimeout);
      this.entryCreateFlushTimeout = null;
    }
    this.pendingEntryCreates.clear();
  }

  /**
   * Stops the store and releases it: the next createRealtimeStore() builds a fresh one rather than
   * resurrecting this one with stale realtime state, and its deriveds stop updating.
   */
  destroy(): void {
    this.stop();
    if (singletonStore === this) {
      singletonStore = null;
    }
    this.releaseReactivity?.();
    this.releaseReactivity = null;
  }

  /**
   * Start polling for data while the tab is hidden. Browsers throttle setInterval in background
   * tabs (Chrome: ~60s minimum), so we set a 30s interval knowing it'll fire roughly once per
   * minute. Each tick backfills only when the socket is down or data is stale, so a
   * connected-but-silent socket is caught within about 5-6 minutes.
   */
  private startBackgroundPolling(): void {
    if (this.backgroundPollInterval) return;

    this.backgroundPollInterval = setInterval(() => {
      // A live socket that delivered within the stale window needs no poll; a dropped or
      // silent one does, since hidden tabs may never see the socket's own disconnect.
      if (!this.websocketClient.isConnected || this.isDataStale()) {
        this.performBackfillIfNeeded(true);
      }
    }, RealtimeStore.BACKGROUND_POLL_MS);
  }

  private isDataStale(): boolean {
    return Date.now() - this.lastEventReceived > RealtimeStore.DATA_STALE_MS;
  }

  /** Stop background polling (called when tab becomes visible again) */
  private stopBackgroundPolling(): void {
    if (this.backgroundPollInterval) {
      clearInterval(this.backgroundPollInterval);
      this.backgroundPollInterval = null;
    }
  }

  /**
   * Queue a refetch of the therapy state, whose reservoir comes from a pump snapshot: one written
   * natively, or one the backend decomposes from a devicestatus asynchronously. Uploaders post
   * devicestatus in bursts, so an already-pending refresh absorbs the burst rather than firing once
   * per document.
   */
  private scheduleDecompositionRefresh(): void {
    if (this.decompositionRefreshTimer) return;

    this.decompositionRefreshTimer = setTimeout(() => {
      this.decompositionRefreshTimer = null;
      void this.refreshCurrentTherapyState();
    }, RealtimeStore.DECOMPOSITION_REFRESH_MS);
  }

  /** Re-read the pump reservoir and chart thresholds from the current therapy state. */
  private async refreshCurrentTherapyState(): Promise<void> {
    if (this.config.shareHost) return;
    (await this.readTherapyState())();
  }

  /**
   * Check if backfill is needed and perform it. Called on visibility change (wake from sleep) and
   * WebSocket reconnection.
   *
   * @param force If true, skip the time threshold check, and run once more after a backfill in
   *   flight, whose reads may have been asked before the data this caller misses was stored
   * @param whole If true, read all the lists hold of the last day rather than what follows their
   *   last read, for a caller that may have missed the edit or the delete of an older row
   */
  private async performBackfillIfNeeded(force = false, whole = false): Promise<void> {
    if (!force && (this.isSyncing || !this.isDataStale())) {
      console.log("[RealtimeStore] No backfill needed");
      return;
    }
    this.backfillAsksRefused = true;
    this.backfillReadsWhole ||= whole;
    await this.askBackfill();
  }

  /** Bumped by {@link stop}, so a run queued before it ends without a read. */
  private stops = 0;
  private backfillAskedAt = 0;
  /** Whether the next run reads the lists whose latest read was refused, as the retry does not. */
  private backfillAsksRefused = false;
  /** Whether the next run reads the whole period each list covers. */
  private backfillReadsWhole = false;

  private askBackfill(): Promise<void> {
    this.backfillAskedAt = this.stops;
    return this.backfill();
  }

  private readonly backfill = singleFlightWithRerun(() => this.readLists());

  /** Reads what each list may lack, and the therapy state. */
  private async readLists(): Promise<void> {
    const asksRefused = this.backfillAsksRefused;
    this.backfillAsksRefused = false;
    const whole = this.backfillReadsWhole;
    this.backfillReadsWhole = false;
    if (this.backfillAskedAt !== this.stops) return;
    if (whole) this.partialReads = 0;
    this.isSyncing = true;
    try {
      const now = Date.now();
      const reservoirRefresh = this.refreshCurrentTherapyState();
      const asked = Object.values(this.lists).filter((list) => asksRefused || !list.refused);
      const landings = await Promise.all(asked.map((list) => list.read(now, whole)));
      await reservoirRefresh;
      const heldRecords = this.recordRows();
      const heldReadings = this.lists.glucose.rows;

      const land = (landings: (() => number)[]) =>
        landings.reduce((count, landOne) => count + landOne(), 0);
      let backfilledCount = land(landings);
      const due = asked.filter((list) => list.wholeDue);
      if (due.length > 0 && this.backfillAskedAt === this.stops) {
        const again = Date.now();
        const wholeLandings = await Promise.all(due.map((list) => list.read(again, true)));
        backfilledCount += land(wholeLandings);
      }
      if (this.recordRows().some((rows, i) => rows !== heldRecords[i])) this.treatmentRevision++;
      if (this.lists.glucose.revises(heldReadings)) this.glucoseRevision++;

      if (backfilledCount > 0) {
        console.log(`[RealtimeStore] Backfilled ${backfilledCount} items`);
        if (!this.learnsByReading) {
          toast.success(
            `Synced ${plural(backfilledCount, ["# missed data point", "# missed data points"])}`
          );
        }
      } else {
        console.log("[RealtimeStore] Backfill complete, no new data");
      }
    } catch (error) {
      console.error("[RealtimeStore] Backfill failed:", error);
      toast.error("Failed to sync missed data");
    } finally {
      this.isSyncing = false;
      this.scheduleGapRead();
    }
  }

  private recordRows(): unknown[] {
    return Object.values(this.lists)
      .filter((list) => list !== this.lists.glucose)
      .map((list) => list.rows);
  }

  /**
   * Arms the next backfill while a list has a gap, and stands down once none has. A refused list
   * waits for the next reconnect, return to view or stale poll. A hidden page reads nothing: its
   * return to view backfills.
   */
  private scheduleGapRead(): void {
    if (!Object.values(this.lists).some((list) => list.failed && !list.refused)) {
      this.clearGapRead();
      return;
    }
    if (this.gapReadTimer || !this._initStarted) return;
    const delay = Math.min(
      RealtimeStore.GAP_READ_MS * 2 ** this.gapReads,
      RealtimeStore.GAP_READ_MAX_MS
    );
    this.gapReadTimer = setTimeout(() => {
      this.gapReadTimer = null;
      if (typeof document !== "undefined" && document.visibilityState !== "visible") return;
      this.gapReads++;
      void this.askBackfill();
    }, delay);
  }

  private clearGapRead(): void {
    if (this.gapReadTimer) clearTimeout(this.gapReadTimer);
    this.gapReadTimer = null;
    this.gapReads = 0;
  }

  /** Any realtime event, whether or not it changed a held array. */
  private markEventReceived(): void {
    this.noticeSleep();
    this.lastEventReceived = Date.now();
    if (this.learnsByReading) return;
    for (const list of Object.values(this.lists)) list.feedArrived();
  }

  private tick(): void {
    this.noticeSleep();
    this.now = Date.now();
    if (this.isDataStale()) for (const list of Object.values(this.lists)) list.feedSilent();
  }

  /** A sleeping computer runs no ticker, and its socket loses what was sent meanwhile. */
  private noticeSleep(): void {
    if (this.tickedAt === null) return;
    const now = Date.now();
    if (Math.abs(now - this.tickedAt) > RealtimeStore.SLEEP_JUMP_MS) this.loseFeed();
    this.tickedAt = now;
  }

  /** Reads what the live feed may have missed, the edit or the delete of any row included. */
  private readMissed(): void {
    this.loseFeed();
    this.statusRevision++;
    this.treatmentRevision++;
    void this.performBackfillIfNeeded(true, true);
  }

  private loseFeed(): void {
    for (const list of Object.values(this.lists)) list.loseFeed();
  }
}

/** Creates a realtime store and sets it in context (singleton - only creates once) */
export function createRealtimeStore(config: WebSocketConfig): RealtimeStore {
  // One process renders for every viewer, so a store that outlived its render, or that two renders
  // shared, would put one person's readings in another's page.
  if (typeof window === "undefined") {
    const store = new RealtimeStore(config);
    setContext(REALTIME_STORE_KEY, store);
    return store;
  }

  // Return existing singleton if already created
  if (singletonStore) {
    setContext(REALTIME_STORE_KEY, singletonStore);
    return singletonStore;
  }

  const store = RealtimeStore.owned(config);
  singletonStore = store;
  setContext(REALTIME_STORE_KEY, store);
  return store;
}

/** Gets the realtime store from context */
export function getRealtimeStore(): RealtimeStore {
  const store = getContext<RealtimeStore>(REALTIME_STORE_KEY);
  if (!store) {
    throw new Error(
      "Realtime store not found. Make sure to call createRealtimeStore in a parent component."
    );
  }
  return store;
}

/** Gets the realtime store from context, returning null if not available */
export function tryGetRealtimeStore(): RealtimeStore | null {
  return getContext<RealtimeStore>(REALTIME_STORE_KEY) ?? null;
}

/**
 * The tenant's chart thresholds: null while the realtime store does not know them, and the shared
 * fallbacks where there is no store to ask. Call during component initialisation, like
 * {@link tryGetRealtimeStore}; `current` is reactive.
 */
export function tenantChartThresholds(): { readonly current: ChartThresholds | null } {
  const store = tryGetRealtimeStore();
  return {
    get current() {
      return resolveChartThresholds(store?.chartThresholds);
    },
  };
}

/**
 * The minimal live-glucose surface a clock face renders. Satisfied by the lightweight polling
 * `PublicClockStore` (anonymous public clock links) and by {@link clockGlucoseSourceOf} over the
 * full {@link RealtimeStore} (authenticated views), so `ClockFaceRenderer` works with either without
 * knowing which one it has.
 */
export interface ClockGlucoseSource {
  /** Null when there is no reading, or it has no value ({@link measuredMgdl}). */
  readonly currentBG: number | null;
  /** The side of the sensor's range glucose was past, so `currentBG` is a stand-in. */
  readonly outsideSensorRange?: SensorRangeSide;
  /** Null when nothing measures a change, so no rise or fall can be claimed. */
  readonly bgDelta: number | null;
  /** Empty when there is no reading, or it carried no direction. */
  readonly direction: string;
  /** Null when there is no reading, so age and staleness have nothing to measure. */
  readonly lastUpdated: number | null;
  readonly demoMode: boolean;
  /** The server's range for the reading, absent until it has classified it. */
  readonly status?: GlucoseStatus;
}

/** What the server says of a reading. */
interface SummaryReads {
  statusOf(reading: Entry | null): GlucoseStatus | undefined;
  changeOf(reading: Entry | null): number | null;
}

export function clockGlucoseSourceOf(
  store: Pick<RealtimeStore, "currentEntry" | "direction" | "demoMode">,
  reads?: SummaryReads
): ClockGlucoseSource {
  return {
    get currentBG() {
      return measuredMgdl(store.currentEntry?.sgv ?? store.currentEntry?.mgdl);
    },
    get outsideSensorRange() {
      return rangeSideOf(store.currentEntry?.outsideSensorRange);
    },
    get bgDelta() {
      return reads?.changeOf(store.currentEntry) ?? null;
    },
    get direction() {
      return this.currentBG === null ? "" : store.direction;
    },
    get lastUpdated() {
      return store.currentEntry?.mills ?? null;
    },
    get demoMode() {
      return store.demoMode;
    },
    get status() {
      return this.currentBG === null ? undefined : reads?.statusOf(store.currentEntry);
    },
  };
}

const CLOCK_GLUCOSE_SOURCE_KEY = "nocturne:app:clock-glucose-source";

/** Provide a {@link ClockGlucoseSource} to descendants (e.g. the public clock route). */
export function setClockGlucoseSource(source: ClockGlucoseSource): void {
  setContext(CLOCK_GLUCOSE_SOURCE_KEY, source);
}

/**
 * Get the clock's glucose source. Prefers an explicitly-provided {@link ClockGlucoseSource} (public
 * clock); falls back to the realtime store so authenticated clock previews keep working unchanged.
 * `reads` gives the fallback source the server's range and change for a reading; a provided source
 * carries its own.
 */
export function getClockGlucoseSource(reads?: SummaryReads): ClockGlucoseSource {
  return (
    getContext<ClockGlucoseSource>(CLOCK_GLUCOSE_SOURCE_KEY) ??
    clockGlucoseSourceOf(getRealtimeStore(), reads)
  );
}
