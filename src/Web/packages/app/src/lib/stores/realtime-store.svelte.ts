// Real-time data store using Svelte 5 Runes and WebSocket integration
import { WebSocketClient } from "#lib/websocket/websocket-client.svelte.js";
import { entryIdentity, namedEntry, unseenEntries } from "./entry-identity";
import { markedRead } from "./notification-read";
import { untilNow } from "#lib/utils/now.js";
import {
  DAY_MS,
  initialReadWindows,
  initialReadsClock,
  initialReadsStash,
  releaseInitialReads,
} from "./initial-reads";
import { relativeAge, toDate } from "#lib/utils/formatting.js";
import { afterNextPaint } from "#lib/utils/after-next-paint.js";
import type { MissingTherapySetting } from "@nocturne/charts";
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
  ApsSnapshot,
  ProfileSummary,
  ChartThresholdsDto,
  SensorGlucose,
  SensorGlucoseClient,
} from "#lib/api/index.js";

/**
 * Nightscout v1/v2 device status shape received via WebSocket and legacy API. The generated client
 * no longer exports this type; define it locally.
 */
export interface DeviceStatus extends PillsDeviceStatus {
  _id?: string;
  uploader?: Record<string, unknown>;
}
import { AlarmUrgency, TrackerRealtimeAction } from "#lib/api/index.js";
import { loudLevel } from "#lib/utils/severity-style.js";
import { reachedStep } from "#lib/components/trackers/schedule.js";
import { mergeEntryRecords, type EntryRecord } from "#lib/constants/entry-categories.js";
import { toast } from "svelte-sonner";
import { isRefusal } from "#lib/forms/submit-error.js";
import { isErrorStatus, presentConnection } from "./connection-indicator.svelte";
import * as alarmState from "#lib/stores/alarm-state.svelte.js";
import { closeAlertNotification, raiseAlertNotification } from "./alert-notifications.svelte";
import { getContext, setContext, untrack } from "svelte";
import {
  apsSnapshotClient,
  bgCheckClient,
  bolusClient,
  carbIntakeClient,
  currentTherapyStateClient,
  deviceEventClient,
  noteClient,
  notificationsClient,
  profileClient,
  sensorGlucoseClient,
  trackerLegacyFallbacksClient,
  trackersClient,
} from "#lib/api/browser-clients.js";
import {
  processPillsData,
  type DeviceStatus as PillsDeviceStatus,
  type ProcessedPillsData,
} from "#lib/api/pills-processor.js";
import { isEntryDocument, isRecordDocument } from "#lib/websocket/payloads.js";
import { isRecord } from "#lib/utils/type-guards.js";
import { SyncPhase, type GlucoseStatus, type V4BasalInjectionStatus } from "@nocturne/api-client";
import { NightscoutEventType } from "#lib/constants/nightscout-event-types.js";
import { toIsoString } from "#lib/utils/api-date.js";
import { singleFlightWithRerun } from "#lib/utils/single-flight.js";
import { resolveChartThresholds, type ChartThresholds } from "@nocturne/charts/core";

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
    type: "sgv",
    sgv: sg.mgdl,
    data_source: sg.dataSource,
  };
}

/** How many readings the recent-readings list shows, and so the fewest the store starts from. */
export const RECENT_READINGS = 5;

/**
 * The readings the store starts from: those since `from`, which the caller sets to the sidebar
 * sparkline's window ({@link GLUCOSE_WINDOW_HOURS}), the only reader of the store's history. The
 * read names no upper end and the server ends it at the clock-skew bound, so it returns a reading
 * stamped a few minutes ahead of the browser's clock and leaves out one stamped hours ahead. An
 * uploader that has been quiet for most of the window still has a current reading, delta and recent
 * list to show, so a sparse window is topped up with the newest readings. A failed read rejects:
 * the caller tells it from a window with no readings.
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

function newestFirst<T extends { mills?: number }>(records: T[]): T[] {
  return records.sort((a, b) => (b.mills || 0) - (a.mills || 0));
}

/** `records`, newest first, with no more than `cap` of them. */
function newestCapped<T extends { mills?: number }>(records: T[], cap: number): T[] {
  return newestFirst(records).slice(0, cap);
}

/**
 * `held` with the rows of `read` it does not hold yet by id, newest first and capped; `held` itself
 * when `read` adds none.
 */
function withUnseen<T extends { id?: string; mills?: number }>(
  held: T[],
  read: T[],
  cap: number
): T[] {
  const unseen = unseenById(held, read);
  return unseen.length === 0 ? held : newestCapped([...held, ...unseen], cap);
}

/** {@link withUnseen} for entries, which are the same reading by `_id` or by reading. */
function withUnseenEntries(held: Entry[], read: Entry[], cap: number): Entry[] {
  const unseen = unseenEntries(held, read);
  return unseen.length === 0 ? held : newestCapped([...held, ...unseen], cap);
}

/** The most records each care array holds. */
const CARE_RECORD_CAP = 500;
/** The most APS snapshots the store holds. */
const APS_SNAPSHOT_CAP = 50;
/** The most glucose entries the store holds. */
const ENTRY_CAP = 1000;
/** The most device statuses the store holds. */
const DEVICE_STATUS_CAP = 100;

type StorageAction = "create" | "update" | "delete";

/**
 * `records` with one native record broadcast applied, newest first, or `records` itself when it
 * changes nothing. A create or update replaces the record by id; one stamped before `windowStart`
 * is outside the store's window, so it is dropped rather than added. A delete removes by id.
 */
function withRecordEvent<T extends { id?: string; mills?: number }>(
  records: T[],
  action: StorageAction,
  event: StorageEvent,
  windowStart: number,
  cap: number
): T[] {
  const doc = action !== "delete" && isRecordDocument<T>(event.doc) ? event.doc : undefined;
  const id = action === "delete" ? event.id : doc?.id;
  if (!id) return records;

  const others = records.filter((record) => record.id !== id);
  if (!doc || (doc.mills ?? 0) < windowStart) {
    return others.length === records.length ? records : others;
  }
  return newestCapped([doc, ...others], cap);
}

const REALTIME_STORE_KEY = "nocturne:app:realtime-store";

/** How a list's first read ended: with a list (possibly empty), or with an error. */
export type ListRead = "loaded" | "failed";

/**
 * The reads a page can draw an empty state from. `trackers` is the definitions and the running
 * instances, which are read and drawn together. `glucose` is the readings, which the entries array
 * holds; `therapyState` is the reservoir, link battery and chart thresholds.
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
  "apsSnapshots",
] as const;

export type ReadList = (typeof READ_LISTS)[number];

/** The lists read as one list of rows; the other reads have their own methods. */
type RowList = Exclude<ReadList, "trackers" | "glucose" | "therapyState">;

type TherapyState = Awaited<
  ReturnType<ReturnType<typeof currentTherapyStateClient>["getCurrentTherapyState"]>
>;

/**
 * What a read answered: its value; `refused` for a refusal, which a share or a caller without the
 * scope gets by design; or null for a failure, which it logs.
 */
async function answerOf<T>(name: string, read: Promise<T>, refused: T): Promise<T | null> {
  try {
    return await read;
  } catch (error) {
    if (isRefusal(error)) return refused;
    console.error(`Failed to load ${name}:`, error);
    return null;
  }
}

/** A backfill read's rows, or null for a failure. */
function backfillRows<T>(name: string, read: Promise<{ data?: T[] }>): Promise<T[] | null> {
  return answerOf(`${name} backfill`, read.then(pageRows), []);
}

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
  /**
   * Ids the server has archived, newest last. A broadcast that crosses the archive on the wire
   * (mark all read sends an update for every notification it touched) must not list one again.
   */
  private archivedIds: string[] = [];
  private static readonly ENTRY_CREATE_BATCH_MS = 100;

  /**
   * True once every starting read is applied, not only the current reading
   * ({@link currentReadingLoaded}).
   */
  isReady = $state(false);

  /**
   * Whether each list's latest read failed, with no entry until it answers. A failed first read
   * leaves the list empty, which a page must not draw as "none": it asks {@link readFailed}. A
   * failed backfill leaves the rows the list holds, which are then known to lack what it missed. A
   * later read or live update that lands clears it.
   */
  private failed = $state<Partial<Record<ReadList, boolean>>>({});

  /** True when the latest read of any of these lists failed and nothing has answered it since. */
  readFailed(...lists: ReadList[]): boolean {
    return lists.some((list) => this.failed[list]);
  }

  private markLoaded(list: ReadList): void {
    this.failed[list] = false;
  }

  /** A read that fails after something answered the list does not undo the answer. */
  private markFailed(list: ReadList): void {
    this.failed[list] ??= true;
  }

  /** A backfill misses data the list holds nothing of, so it fails a list that had answered. */
  private markBackfillFailed(list: ReadList): void {
    this.failed[list] = true;
  }

  /**
   * Reads a list from `from` to `to` and returns what holds the answer, so a caller picks when it
   * lands. The one path of a list's first read and of the re-read of a failed one.
   */
  private readList(list: RowList, from: string, to: string): Promise<() => void> {
    const day = <T>(client: {
      getAll(from: string, to: string, limit: number): Promise<{ data?: T[] }>;
    }) => client.getAll(from, to, CARE_RECORD_CAP).then(pageRows);
    switch (list) {
      case "notifications":
        return this.landing(list, notificationsClient().getNotifications(), (rows) =>
          this.holdServedNotifications(rows)
        );
      case "boluses":
        return this.landing(
          list,
          day(bolusClient()),
          (rows) => (this.boluses = withUnseen(this.boluses, rows, CARE_RECORD_CAP))
        );
      case "carbIntakes":
        return this.landing(
          list,
          day(carbIntakeClient()),
          (rows) => (this.carbIntakes = withUnseen(this.carbIntakes, rows, CARE_RECORD_CAP))
        );
      case "bgChecks":
        return this.landing(
          list,
          day(bgCheckClient()),
          (rows) => (this.bgChecks = withUnseen(this.bgChecks, rows, CARE_RECORD_CAP))
        );
      case "notes":
        return this.landing(
          list,
          day(noteClient()),
          (rows) => (this.notes = withUnseen(this.notes, rows, CARE_RECORD_CAP))
        );
      case "deviceEvents":
        return this.landing(
          list,
          day(deviceEventClient()),
          (rows) => (this.deviceEvents = withUnseen(this.deviceEvents, rows, CARE_RECORD_CAP))
        );
      case "apsSnapshots":
        return this.landing(
          list,
          apsSnapshotClient().getAll(from, to, APS_SNAPSHOT_CAP).then(pageRows),
          (rows) => (this.apsSnapshots = withUnseen(this.apsSnapshots, rows, APS_SNAPSHOT_CAP))
        );
    }
  }

  private async landing<T>(
    list: RowList,
    read: Promise<T[]>,
    hold: (rows: T[]) => void
  ): Promise<() => void> {
    const rows = await answerOf(list, read, []);
    return () => (rows === null ? this.markFailed(list) : this.answer(list, rows, hold));
  }

  private answer<T>(list: RowList, rows: T[], hold: (rows: T[]) => void): void {
    hold(rows);
    this.markLoaded(list);
  }

  /**
   * Reads the glucose window and returns what holds the answer, as {@link readList} does. The one
   * path of the first read and of the re-read of a failed one.
   */
  private async readGlucose(from: string): Promise<() => void> {
    const rows = await answerOf(
      "glucose readings",
      loadInitialGlucose(sensorGlucoseClient(), from),
      []
    );
    return () => {
      if (rows === null) return this.markFailed("glucose");
      this.entries = withUnseenEntries(this.entries, rows, ENTRY_CAP);
      this.markLoaded("glucose");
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
      this.chartThresholds = answer.state?.thresholds ?? null;
      this.markLoaded("therapyState");
    };
  }

  /**
   * Reads again every list whose latest read failed. The rows merge with any a live update brought
   * meanwhile, as do the readings. The notifications are replaced rather than merged, so their
   * re-read lands only while the list is still failed: a newer read may have loaded it, with a push
   * or a mark-read the older answer lacks. The trackers are re-read by `refreshTrackers` beside
   * this.
   */
  private rereadFailedLists(): void {
    const { oneDayAgo, to, glucoseFrom } = initialReadWindows(Date.now());
    if (this.failed.glucose) void this.readGlucose(glucoseFrom).then((land) => land());
    if (this.failed.therapyState) void this.refreshCurrentTherapyState();
    for (const list of READ_LISTS) {
      if (list === "trackers" || list === "glucose" || list === "therapyState") continue;
      if (!this.failed[list]) continue;
      void this.readList(list, oneDayAgo, to).then((land) => {
        if (list !== "notifications" || this.failed.notifications) land();
      });
    }
  }

  /**
   * True once the starting readings, loop snapshots and therapy state are applied; ahead of
   * {@link isReady}.
   */
  currentReadingLoaded = $state(false);

  /** Current time state (updated every second) */
  now = $state(Date.now());
  private timeInterval: ReturnType<typeof setTimeout> | null = null;

  /** When any realtime event last arrived; drives the stale check and the backfill skip. */
  private lastEventReceived = Date.now();

  /** Where the next backfill starts, before the margin and the newest-held check. */
  private backfillCursor = Date.now();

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

  /** How far before the cursor a backfill reaches, to catch records stamped just before an event. */
  private static readonly BACKFILL_MARGIN_MS = 2 * 60_000;

  /** Pending refetch of the records the backend derives from devicestatus. */
  private decompositionRefreshTimer: ReturnType<typeof setTimeout> | null = null;
  private static readonly DECOMPOSITION_REFRESH_MS = 3_000;
  private static readonly ARCHIVED_IDS_KEPT = 200;

  /** Whether the socket connected once already, so a connect is a reconnection. */
  private connectedBefore = false;

  /** Pending refetch of the legacy fallbacks after device events arrived. */
  private legacyFallbacksRefreshTimer: ReturnType<typeof setTimeout> | null = null;

  /** Reactive state using Svelte 5 runes - using $state.raw for arrays to avoid deep proxy issues */
  entries = $state.raw<Entry[]>([]);
  deviceStatuses = $state.raw<DeviceStatus[]>([]);
  profile = $state<ProfileSummary | null>(null);
  trackerInstances = $state.raw<TrackerInstanceDto[]>([]);
  /** Bumped when a realtime tracker Complete or Delete changes what the history lists. */
  trackerHistoryRevision = $state(0);
  trackerDefinitions = $state.raw<TrackerDefinitionDto[]>([]);
  /** The legacy consumable ages no tracker covers; empty for a reader the server shows none. */
  legacyFallbacks = $state.raw<LegacyFallbackDto[]>([]);
  /** The legacy consumables trackers cover, with the definitions covering each. */
  legacyCoverage = $state.raw<LegacyCoverageDto[]>([]);
  inAppNotifications = $state.raw<InAppNotificationDto[]>([]);

  /**
   * Bumped on every legacy treatments event, which the store does not otherwise apply, and on every
   * native record event, whose in-place update leaves the record arrays' length and ends
   * unchanged.
   */
  treatmentRevision = $state(0);

  /**
   * The writing form calls this for its own v4 writes. Their record broadcast does not reach a
   * session whose socket is down or whose history is clamped, so the writer's own chart would
   * otherwise wait for a backfill.
   */
  noteTreatmentWrite(): void {
    this.treatmentRevision++;
  }

  /** V4 record types — used by dashboard and entry components */
  boluses = $state.raw<Bolus[]>([]);
  carbIntakes = $state.raw<CarbIntake[]>([]);
  bgChecks = $state.raw<BGCheck[]>([]);
  notes = $state.raw<Note[]>([]);
  deviceEvents = $state.raw<DeviceEvent[]>([]);
  apsSnapshots = $state.raw<ApsSnapshot[]>([]);
  /** Server-calculated IOB for the IOB pill's fallback, set by the authenticated layout. */
  calculatedIob = $state<number | undefined>();
  /**
   * Whether the server has no IOB because no insulin action time is set, set by the authenticated
   * layout.
   */
  noInsulinActionTime = $state(false);
  /** The settings whose absence leaves the server with no COB, set by the authenticated layout. */
  cobMissingSettings = $state<readonly MissingTherapySetting[]>([]);
  /** Server-calculated COB for the COB pill's fallback, set by the authenticated layout. */
  calculatedCob = $state<number | undefined>();
  /** Server-read last long-acting dose for the Basal pill, set by the authenticated layout. */
  calculatedBasalInjection = $state<V4BasalInjectionStatus | undefined>();

  /**
   * Latest pump reservoir (units), null when the pump reports no numeric level or the read of the
   * therapy state failed ({@link readFailed}). A pill with a null value is hidden, not drawn as
   * "none": a failed read must not claim the pump reported nothing. The link battery voltage and
   * the chart thresholds are null in the same cases.
   */
  currentReservoir = $state<number | null>(null);

  /** Latest battery voltage of the uploader's link to the pump, null when none is reported. */
  currentLinkBatteryVoltage = $state<number | null>(null);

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
   * Meter and calibration entries share the entries collection, but the current reading, its delta
   * and its trend are the CGM's, matching the summary's `current` on `mills`.
   */
  private sensorReadingsNewestFirst = $derived(
    this.entries.filter((e) => e.type === "sgv").sort((a, b) => (b.mills || 0) - (a.mills || 0))
  );

  currentEntry = $derived(this.sensorReadingsNewestFirst[0] ?? null);

  demoMode = $derived(this.entries.some((e) => e.data_source === "demo-service"));

  previousEntry = $derived(this.sensorReadingsNewestFirst[1] ?? null);

  /** Current glucose values */
  currentBG = $derived(this.currentEntry?.sgv ?? this.currentEntry?.mgdl ?? 0);
  previousBG = $derived(this.previousEntry?.sgv ?? this.previousEntry?.mgdl ?? null);

  bgDelta = $derived(
    glucoseDelta(
      this.currentEntry?.delta,
      this.currentEntry?.sgv ?? this.currentEntry?.mgdl ?? null,
      this.previousBG
    )
  );

  /**
   * Trend direction exactly as the reading carried it, empty when it carried none. Consumers render
   * the unknown state; substituting a drawable direction here would report a trend the CGM never
   * sent.
   */
  direction = $derived(this.currentEntry?.direction ?? "");

  /** Time since last update */
  lastUpdated = $derived(this.currentEntry?.mills || Date.now());
  timeSinceUpdate = $derived.by(() => {
    return this.now - this.lastUpdated;
  });

  /** Human readable time since last update */
  timeSinceReading = $derived(relativeAge(this.lastUpdated, { now: this.now }));

  /**
   * `now` at minute resolution, so windows cut from it re-evaluate once a minute rather than every
   * tick.
   */
  nowMinute = $derived(Math.floor(this.now / 60_000) * 60_000);

  /** Recent v4 entries — merged boluses + carb intakes + bg checks + notes + device events */
  recentEntries = $derived.by((): EntryRecord[] => {
    const oneDayAgo = this.nowMinute - 24 * 60 * 60 * 1000;
    return mergeEntryRecords({
      boluses: this.boluses.filter((b) => (b.mills ?? 0) > oneDayAgo),
      carbIntakes: this.carbIntakes.filter((c) => (c.mills ?? 0) > oneDayAgo),
      bgChecks: this.bgChecks.filter((b) => (b.mills ?? 0) > oneDayAgo),
      notes: this.notes.filter((n) => (n.mills ?? 0) > oneDayAgo),
      deviceEvents: this.deviceEvents.filter((d) => (d.mills ?? 0) > oneDayAgo),
    });
  });

  /** Processed pills data (COB, IOB, Loop, Basal) */
  pillsData = $derived.by((): ProcessedPillsData => {
    // Use hardcoded mg/dL - components handle display formatting themselves
    return processPillsData(
      this.deviceStatuses,
      this.apsSnapshots,
      this.boluses,
      this.carbIntakes,
      this.profile,
      {
        units: "mg/dL",
        calculatedIob: this.calculatedIob,
        calculatedCob: this.calculatedCob,
        basalInjection: this.calculatedBasalInjection,
      }
    );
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
      this.timeInterval = setInterval(() => {
        this.now = Date.now();
      }, 1000);

      // Foreground safety net: while visible the dashboard relies solely on the realtime
      // socket. A silently-stalled socket (still "connected" but not delivering) otherwise
      // only recovers on refocus/reload. Re-check periodically; backfill once data is stale.
      this.foregroundPollInterval = setInterval(() => {
        if (document.visibilityState !== "visible") return;
        if (this.isDataStale()) {
          this.performBackfillIfNeeded(true);
        }
      }, RealtimeStore.FOREGROUND_POLL_MS);

      // Add visibility change listener for sleep/wake detection (tab switching)
      this.handleVisibilityChange = () => {
        if (document.visibilityState === "visible") {
          // Snap now immediately so time-since displays don't lag
          this.now = Date.now();
          this.stopBackgroundPolling();
          this.clearDisconnectNotice();
          this.websocketClient.ensureConnected();
          if (!this.websocketClient.isConnected) this.scheduleDisconnectNotice();
          console.log("[RealtimeStore] Page became visible, backfilling missed data...");
          // Always backfill on return — timers are unreliable in hidden tabs
          // so we can't trust lastEventReceived to be meaningful
          this.performBackfillIfNeeded(true);
          void this.refreshTrackers();
          this.rereadFailedLists();
        } else {
          this.clearDisconnectNotice();
          console.log("[RealtimeStore] Page hidden, starting background polling...");
          this.startBackgroundPolling();
        }
      };
      document.addEventListener("visibilitychange", this.handleVisibilityChange);

      // Add window focus listener for app switching (browser stays visible but loses focus)
      this.handleWindowFocus = () => {
        this.now = Date.now();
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
      const {
        oneDayAgo,
        to: now,
        glucoseFrom,
      } = initialReadWindows(initialReadsClock(initialReadsStash(), Date.now()));
      const currentReading = Promise.all([
        this.readGlucose(glucoseFrom),
        this.readList("apsSnapshots", oneDayAgo, now),
        this.config.shareHost ? Promise.resolve(null) : this.readTherapyState(),
      ]);
      void this.readLegacyFallbacks();
      const rest = Promise.all([
        profileClient()
          .getProfileSummary()
          .catch(() => null),
        answerOf("tracker definitions", trackersClient().getDefinitions(), []),
        answerOf("active trackers", trackersClient().getActiveInstances(), []),
        Promise.all(
          (
            [
              "notifications",
              "boluses",
              "carbIntakes",
              "bgChecks",
              "notes",
              "deviceEvents",
            ] as const
          ).map((list) => this.readList(list, oneDayAgo, now))
        ),
      ]);
      this.websocketClient.prefetchTicket();
      releaseInitialReads();

      const [landGlucose, landApsSnapshots, landTherapyState] = await currentReading;
      // Defer state updates to a microtask to completely break out of the
      // current reactive cycle. This prevents effect_update_depth_exceeded errors
      // when components with PersistedState dependencies are also initializing.
      queueMicrotask(() => {
        landGlucose();
        landApsSnapshots();
        landTherapyState?.();
        this.currentReadingLoaded = true;
      });

      const [profileData, trackerDefs, trackerActive, landings] = await rest;
      await new Promise<void>((resolve) => afterNextPaint(resolve));

      if (profileData) {
        this.profile = profileData;
      }
      // An empty list is an answer (no trackers, or none running); only a failed read keeps state.
      if (trackerDefs) {
        this.trackerDefinitions = trackerDefs;
      }
      if (trackerActive) {
        this.trackerInstances = trackerActive;
      }
      if (!trackerDefs || !trackerActive) this.markFailed("trackers");
      for (const land of landings) land();
      this.isReady = true;
    } catch (error) {
      console.error("Failed to fetch historical data:", error);
      toast.error("Failed to load historical data");
      // Still mark as ready to unblock UI
      for (const list of READ_LISTS) this.markFailed(list);
      this.currentReadingLoaded = true;
      this.isReady = true;
    }

    // Connect to WebSocket bridge
    this.websocketClient.connect();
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
      // caused missed data, even if the gap was under 5 minutes.
      this.performBackfillIfNeeded(true);
      // The first connect follows the starting reads; a later one may have missed tracker events.
      if (this.connectedBefore) void this.refreshTrackers();
      this.connectedBefore = true;
    });

    this.websocketClient.on("disconnect", () => {
      this.scheduleDisconnectNotice();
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

    if (holdsUnseenRow(this.entries, event.data, unseenEntries)) this.markLoaded("glucose");
    const entries = withUnseenEntries(this.entries, event.data, ENTRY_CAP);
    if (entries !== this.entries) {
      this.advanceBackfillCursor();
      this.entries = entries;
    }
  }

  /** Apply a native record broadcast to the array its `recordType` names; the store holds no other. */
  private handleRecordEvent(action: StorageAction, event: StorageEvent): void {
    const windowStart = Date.now() - DAY_MS;
    const apply = <T extends { id?: string; mills?: number }>(
      list: ReadList,
      records: T[],
      cap: number
    ): T[] => {
      const next = withRecordEvent<T>(records, action, event, windowStart, cap);
      if (next !== records) {
        if (holdsUnseenRow(records, next, unseenById)) this.markLoaded(list);
        this.treatmentRevision++;
        if (action !== "delete") this.advanceBackfillCursor();
      }
      return next;
    };
    switch (event.recordType) {
      case "bolus":
        this.boluses = apply<Bolus>("boluses", this.boluses, CARE_RECORD_CAP);
        break;
      case "carbIntake":
        this.carbIntakes = apply<CarbIntake>("carbIntakes", this.carbIntakes, CARE_RECORD_CAP);
        break;
      case "bgCheck":
        this.bgChecks = apply<BGCheck>("bgChecks", this.bgChecks, CARE_RECORD_CAP);
        break;
      case "note":
        this.notes = apply<Note>("notes", this.notes, CARE_RECORD_CAP);
        break;
      case "deviceEvent":
        this.deviceEvents = apply<DeviceEvent>("deviceEvents", this.deviceEvents, CARE_RECORD_CAP);
        this.scheduleLegacyFallbacksRefresh();
        break;
      case "apsSnapshot":
        this.apsSnapshots = apply<ApsSnapshot>("apsSnapshots", this.apsSnapshots, APS_SNAPSHOT_CAP);
        break;
    }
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
        this.advanceBackfillCursor();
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
    this.entryCreateFlushTimeout = null;
    if (this.pendingEntryCreates.size === 0) return;

    const pending = [...this.pendingEntryCreates.values()];
    this.pendingEntryCreates.clear();

    if (!holdsUnseenRow(this.entries, pending, unseenEntries)) return;

    this.advanceBackfillCursor();
    const additions = unseenEntries(this.entries, pending);
    this.entries = newestCapped([...additions.reverse(), ...this.entries], ENTRY_CAP);
    this.markLoaded("glucose");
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
      const index = this.entries.findIndex(namedEntry(doc));
      if (index !== -1) {
        this.entries = [...this.entries.slice(0, index), doc, ...this.entries.slice(index + 1)];
      } else {
        // If not found, treat as create
        this.handleCreate(event);
      }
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

    if (colName === "entries" && isEntryDocument(doc)) {
      this.pendingEntryCreates.delete(entryIdentity(doc));
      const named = namedEntry(doc);
      this.entries = this.entries.filter((entry) => !named(entry));
    }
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
    // Clear alarm overlay, sound, and snooze state
    alarmState.clear();

    toast.success("Glucose alarm cleared");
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
  }

  /**
   * Reads the legacy fallbacks and applies them unless a read started later was applied first. A
   * failed read applies nothing and holds back no other read. Never rejects.
   */
  private async readLegacyFallbacks(): Promise<void> {
    const read = ++this.legacyFallbacksStarted;
    let found: LegacyFallbacksDto;
    try {
      found = await trackerLegacyFallbacksClient().getLegacyFallbacks();
    } catch (error) {
      console.error("Failed to read legacy fallbacks:", error);
      return;
    }
    if (read <= this.legacyFallbacksApplied) return;
    this.legacyFallbacksApplied = read;
    this.legacyFallbacks = found.fallbacks ?? [];
    this.legacyCoverage = found.covered ?? [];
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

      case TrackerRealtimeAction.Ack: {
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

  /**
   * Optimistically marks the notifications `match` accepts read, ahead of the server's
   * notificationUpdated broadcast. The returned function undoes it for each one no broadcast has
   * replaced since.
   */
  markNotificationsRead(match: (notification: InAppNotificationDto) => boolean): () => void {
    const before = this.inAppNotifications;
    const marked = markedRead(before, match);
    const changed = marked.flatMap((n, i) => (n === before[i] ? [] : [[n, before[i]] as const]));
    this.inAppNotifications = marked;
    return () => {
      this.inAppNotifications = this.inAppNotifications.map(
        (n) => changed.find(([optimistic]) => optimistic === n)?.[1] ?? n
      );
    };
  }

  /**
   * Applies a saved bell switch to the listed notifications of `type`. The API has refused the
   * switch for a type that always shows, so it only reaches a type the member can turn off.
   */
  setShownInBell(type: string, shownInBell: boolean): void {
    const apply = (n: InAppNotificationDto) =>
      n.type === type && n.shownInBell !== shownInBell ? { ...n, shownInBell } : n;
    this.inAppNotifications = this.inAppNotifications.map(apply);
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
    this.inAppNotifications = this.inAppNotifications.filter((n) => n.id !== id);
    return {
      settle: () => {
        delete this.pendingRemovals[id];
        this.rememberArchived(id);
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
    this.archivedIds = this.archivedIds.filter((id) => id !== notification.id);
    if (!this.addNotification(notification)) return;
    raiseAlertNotification(notification);
    void this.refreshNotificationActions();
  }

  /**
   * Takes each listed notification's actions from the list the server serves this session. Pushes
   * that arrive while a read is in flight share one more read.
   */
  private readonly refreshNotificationActions = singleFlightWithRerun(() =>
    this.mergeServedActions()
  );

  private async mergeServedActions(): Promise<void> {
    let served: InAppNotificationDto[];
    try {
      served = await notificationsClient().getNotifications();
    } catch {
      return;
    }
    if (this.failed.notifications) {
      this.answer("notifications", served, (rows) => this.holdServedNotifications(rows));
      return;
    }
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a lookup for this merge; nothing renders from it
    const actions = new Map(served.map((n) => [n.id, n.actions]));
    const withServed = (n: InAppNotificationDto) =>
      actions.has(n.id) ? { ...n, actions: actions.get(n.id) } : n;
    this.inAppNotifications = this.inAppNotifications.map(withServed);
    for (const [id, pending] of Object.entries(this.pendingRemovals)) {
      this.pendingRemovals[id] = withServed(pending);
    }
  }

  /**
   * Holds the list the server serves, less the notifications this session is dismissing or
   * archived.
   */
  private holdServedNotifications(served: InAppNotificationDto[]): void {
    this.inAppNotifications = served.filter(
      (n) => !(n.id && (n.id in this.pendingRemovals || this.archivedIds.includes(n.id)))
    );
  }

  /** Adds a notification not yet listed; false when it already was. */
  private addNotification(notification: InAppNotificationDto): boolean {
    if (this.inAppNotifications.some((n) => n.id === notification.id)) return false;
    this.inAppNotifications = [notification, ...this.inAppNotifications];
    return true;
  }

  /** Handle notification archived from SignalR */
  private handleNotificationArchived(notification: InAppNotificationDto): void {
    if (notification.id) {
      delete this.pendingRemovals[notification.id];
      this.rememberArchived(notification.id);
    }
    this.inAppNotifications = this.inAppNotifications.filter((n) => n.id !== notification.id);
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
      this.inAppNotifications = this.inAppNotifications.map((n) =>
        n.id === notification.id ? { ...notification, actions: n.actions } : n
      );
    } else if (this.addNotification(notification)) {
      void this.refreshNotificationActions();
    }
  }

  /* Type guards for runtime type checking */
  private isEntry(obj: unknown): obj is Entry {
    return isEntryDocument(obj) && ("sgv" in obj || "mgdl" in obj || "mmol" in obj);
  }

  /**
   * The nested loop/openaps/pump shapes are the Nightscout uploader contract and are taken on
   * trust; the pills processor reads them null-safely.
   */
  private isDeviceStatus(obj: unknown): obj is DeviceStatus {
    return isRecord(obj) && ("device" in obj || "loop" in obj || "openaps" in obj || "pump" in obj);
  }

  /**
   * Find a v4 entry record by the treatmentId used in chart markers. Chart markers use `LegacyId ??
   * Id.ToString()` as treatmentId, so we match against both `legacyId` and `id` on v4 records.
   */
  findEntryByTreatmentId(treatmentId: string): EntryRecord | undefined {
    const bolus = this.boluses.find((b) => b.id === treatmentId || b.legacyId === treatmentId);
    if (bolus) return { kind: "bolus", data: bolus };

    const carb = this.carbIntakes.find((c) => c.id === treatmentId || c.legacyId === treatmentId);
    if (carb) return { kind: "carbs", data: carb };

    const bg = this.bgChecks.find((b) => b.id === treatmentId || b.legacyId === treatmentId);
    if (bg) return { kind: "bgCheck", data: bg };

    const note = this.notes.find((n) => n.id === treatmentId || n.legacyId === treatmentId);
    if (note) return { kind: "note", data: note };

    const de = this.deviceEvents.find((d) => d.id === treatmentId || d.legacyId === treatmentId);
    if (de) return { kind: "deviceEvent", data: de };

    return undefined;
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
    return results;
  }

  /** Authenticate with API secret */
  authenticate(apiSecret: string): void {
    this.websocketClient.authenticate(apiSecret);
  }

  /** Join specific data rooms for targeted updates */
  joinRoom(room: string): void {
    this.websocketClient.joinRoom(room);
  }

  /** Get connection info */
  getConnectionInfo() {
    return this.websocketClient.getConnectionInfo();
  }

  /** Manual reconnection */
  reconnect(): void {
    this.websocketClient.disconnect();
    setTimeout(() => {
      this.websocketClient.connect();
    }, 1000);
  }

  /** Manual sync - fetch data since last update (exposed for UI trigger) */
  async syncData(): Promise<void> {
    const startTime = Date.now();
    await this.performBackfillIfNeeded(true);

    // Ensure syncing state shows for at least 1 second for visual feedback
    const elapsed = Date.now() - startTime;
    const minDisplayTime = 1000;
    if (elapsed < minDisplayTime) {
      await new Promise((resolve) => setTimeout(resolve, minDisplayTime - elapsed));
    }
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
    this.clearDisconnectNotice();
    if (this.decompositionRefreshTimer) {
      clearTimeout(this.decompositionRefreshTimer);
      this.decompositionRefreshTimer = null;
    }
    if (this.legacyFallbacksRefreshTimer) {
      clearTimeout(this.legacyFallbacksRefreshTimer);
      this.legacyFallbacksRefreshTimer = null;
    }
    if (this.timeInterval) {
      clearInterval(this.timeInterval);
    }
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
   * Queue a refetch of the records the backend derives from a devicestatus write (APS snapshots,
   * pump snapshots), which it decomposes asynchronously. Uploaders post devicestatus in bursts, so
   * an already-pending refresh absorbs the burst rather than firing once per document.
   */
  private scheduleDecompositionRefresh(): void {
    if (this.decompositionRefreshTimer) return;

    this.decompositionRefreshTimer = setTimeout(() => {
      this.decompositionRefreshTimer = null;
      void this.refreshLatestApsSnapshot();
      void this.refreshCurrentTherapyState();
    }, RealtimeStore.DECOMPOSITION_REFRESH_MS);
  }

  /** Re-read the pump reservoir and chart thresholds from the current therapy state. */
  private async refreshCurrentTherapyState(): Promise<void> {
    if (this.config.shareHost) return;
    (await this.readTherapyState())();
  }

  /** Fetch the most recent APS snapshots and merge any new ones into the store. */
  private async refreshLatestApsSnapshot(): Promise<void> {
    try {
      const { from, to } = untilNow(Date.now() - 5 * 60 * 1000);
      const snapshots = pageRows(await apsSnapshotClient().getAll(from, to, 5));
      if (snapshots.length === 0) return;
      this.apsSnapshots = withUnseen(this.apsSnapshots, snapshots, APS_SNAPSHOT_CAP);
    } catch {
      // Non-critical — pills will update on next backfill
    }
  }

  /**
   * Check if backfill is needed and perform it. Called on visibility change (wake from sleep) and
   * WebSocket reconnection.
   *
   * @param force If true, skip the time threshold check (for manual sync)
   */
  private async performBackfillIfNeeded(force = false): Promise<void> {
    // Skip if already syncing
    if (this.isSyncing) {
      return;
    }

    const timeSinceLastData = Date.now() - this.lastEventReceived;

    // Only backfill if more than 5 minutes have passed (unless forced)
    if (!force && timeSinceLastData < RealtimeStore.DATA_STALE_MS) {
      console.log("[RealtimeStore] Data is recent, skipping backfill");
      return;
    }

    this.isSyncing = true;
    const backfillFrom = this.backfillStart();
    const { from: backfillFromDate, to: nowDate } = untilNow(backfillFrom);
    const backfillTo = Date.parse(nowDate);

    console.log(
      `[RealtimeStore] Backfilling data from ${backfillFromDate} ` +
        `(${Math.round((Date.now() - backfillFrom) / 60000)} minutes ago)`
    );

    try {
      // Fetch all data types since last received using existing API methods
      const reservoirRefresh = this.refreshCurrentTherapyState();
      const [entries, boluses, carbIntakes, bgChecks, notes, devEvents, newApsSnapshots] =
        await Promise.all([
          answerOf(
            "glucose backfill",
            sensorGlucoseClient()
              .getTrusted(backfillFromDate, nowDate, ENTRY_CAP)
              .then((r) => pageRows(r).map(sensorGlucoseToEntry)),
            []
          ),
          backfillRows("boluses", bolusClient().getAll(backfillFromDate, nowDate, CARE_RECORD_CAP)),
          backfillRows(
            "carbIntakes",
            carbIntakeClient().getAll(backfillFromDate, nowDate, CARE_RECORD_CAP)
          ),
          backfillRows(
            "bgChecks",
            bgCheckClient().getAll(backfillFromDate, nowDate, CARE_RECORD_CAP)
          ),
          backfillRows("notes", noteClient().getAll(backfillFromDate, nowDate, CARE_RECORD_CAP)),
          backfillRows(
            "deviceEvents",
            deviceEventClient().getAll(backfillFromDate, nowDate, CARE_RECORD_CAP)
          ),
          backfillRows("apsSnapshots", apsSnapshotClient().getAll(backfillFromDate, nowDate, 20)),
        ]);
      await reservoirRefresh;

      let backfilledCount = 0;

      if (entries === null) {
        this.markBackfillFailed("glucose");
      } else if (entries.length > 0) {
        this.markLoaded("glucose");
        backfilledCount += unseenEntries(this.entries, entries).length;
        this.entries = withUnseenEntries(this.entries, entries, ENTRY_CAP);
      }

      backfilledCount += this.backfillList(
        "boluses",
        this.boluses,
        boluses,
        CARE_RECORD_CAP,
        (rows) => (this.boluses = rows)
      );
      backfilledCount += this.backfillList(
        "carbIntakes",
        this.carbIntakes,
        carbIntakes,
        CARE_RECORD_CAP,
        (rows) => (this.carbIntakes = rows)
      );
      backfilledCount += this.backfillList(
        "bgChecks",
        this.bgChecks,
        bgChecks,
        CARE_RECORD_CAP,
        (rows) => (this.bgChecks = rows)
      );
      backfilledCount += this.backfillList(
        "notes",
        this.notes,
        notes,
        CARE_RECORD_CAP,
        (rows) => (this.notes = rows)
      );
      backfilledCount += this.backfillList(
        "deviceEvents",
        this.deviceEvents,
        devEvents,
        CARE_RECORD_CAP,
        (rows) => (this.deviceEvents = rows)
      );
      this.backfillList(
        "apsSnapshots",
        this.apsSnapshots,
        newApsSnapshots,
        APS_SNAPSHOT_CAP,
        (rows) => (this.apsSnapshots = rows)
      );

      this.backfillCursor = backfillTo;

      if (backfilledCount > 0) {
        console.log(`[RealtimeStore] Backfilled ${backfilledCount} items`);
        toast.success(`Synced ${backfilledCount} missed data points`);
      } else {
        console.log("[RealtimeStore] Backfill complete, no new data");
      }
    } catch (error) {
      console.error("[RealtimeStore] Backfill failed:", error);
      toast.error("Failed to sync missed data");
    } finally {
      this.isSyncing = false;
    }
  }

  /**
   * Merges a backfill's rows into a held array and returns how many the array did not hold. A
   * failed read (null) marks the list failed and merges nothing. An empty answer covers only the
   * backfill's window, not what a failed read missed, so it leaves a failed mark in place.
   */
  private backfillList<T extends { id?: string; mills?: number }>(
    list: RowList,
    held: T[],
    read: T[] | null,
    cap: number,
    hold: (rows: T[]) => void
  ): number {
    if (read === null) {
      this.markBackfillFailed(list);
      return 0;
    }
    if (read.length === 0) return 0;
    this.markLoaded(list);
    hold(withUnseen(held, read, cap));
    return unseenById(held, read).length;
  }

  /** Any realtime event, whether or not it changed a held array. */
  private markEventReceived(): void {
    this.lastEventReceived = Date.now();
  }

  /** A realtime event merged a record into a held array. */
  private advanceBackfillCursor(): void {
    this.backfillCursor = Date.now();
  }

  /**
   * Where a backfill starts: a margin before the cursor or the newest held record, whichever is
   * earlier, and never before the store's window.
   */
  private backfillStart(): number {
    const newestHeld = Math.max(
      this.newestMills(this.entries),
      this.newestMills(this.deviceStatuses),
      this.newestMills(this.boluses),
      this.newestMills(this.carbIntakes),
      this.newestMills(this.bgChecks),
      this.newestMills(this.notes),
      this.newestMills(this.deviceEvents),
      this.newestMills(this.apsSnapshots)
    );
    const earliest = Math.min(this.backfillCursor, newestHeld);
    return Math.max(earliest - RealtimeStore.BACKFILL_MARGIN_MS, Date.now() - DAY_MS);
  }

  private newestMills(records: readonly { mills?: number }[]): number {
    return records.reduce((newest, record) => Math.max(newest, record.mills ?? 0), 0);
  }
}

/**
 * Whether `rows` hold one the list `held` lacks, by the list's own identity. Only such a row
 * answers a failed read: a delete or an update of a held row brings none.
 */
function holdsUnseenRow<T>(
  held: readonly T[],
  rows: readonly T[],
  unseen: (known: readonly T[], pending: readonly T[]) => T[]
): boolean {
  return unseen(held, rows).length > 0;
}

/** The pending records whose `id` is not among the known ones. */
function unseenById<T extends { id?: string }>(known: readonly T[], pending: readonly T[]): T[] {
  const ids = new Set(known.map((record) => record.id));
  return pending.filter((record) => !ids.has(record.id));
}

/** Creates a realtime store and sets it in context (singleton - only creates once) */
export function createRealtimeStore(config: WebSocketConfig): RealtimeStore {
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
 * The tenant's chart thresholds with the shared fallbacks laid over whatever the realtime store has
 * not loaded. Call during component initialisation, like {@link tryGetRealtimeStore}; `current` is
 * reactive.
 */
export function tenantChartThresholds(): { readonly current: ChartThresholds } {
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
  /** Null when there is no reading; a face must not present a stand-in as one. */
  readonly currentBG: number | null;
  /** Null when nothing measures a change, so no rise or fall can be claimed. */
  readonly bgDelta: number | null;
  /** Empty when the reading carried no direction. */
  readonly direction: string;
  /** Null when there is no reading, so age and staleness have nothing to measure. */
  readonly lastUpdated: number | null;
  readonly demoMode: boolean;
  /** The server's range for the reading, absent until it has classified it. */
  readonly status?: GlucoseStatus;
}

/**
 * The change a surface may show: the reading's own delta, else the gap to the previous reading.
 * Null when there is neither, since a lone reading is not a rise from zero.
 */
export function glucoseDelta(
  carried: number | null | undefined,
  currentBG: number | null | undefined,
  previousBG: number | null | undefined
): number | null {
  if (carried != null) return carried;
  if (currentBG == null || previousBG == null) return null;
  return currentBG - previousBG;
}

/**
 * The store's own `currentBG`/`lastUpdated` fall back to 0 and the current time for the dashboard
 * tiles, which cannot tell an absent reading from a real one.
 */
export function clockGlucoseSourceOf(
  store: Pick<RealtimeStore, "currentEntry" | "previousEntry" | "direction" | "demoMode">,
  statusOf?: (mills: number | undefined) => GlucoseStatus | undefined
): ClockGlucoseSource {
  const mgdlOf = (entry: Entry | null) => entry?.sgv ?? entry?.mgdl ?? null;
  return {
    get currentBG() {
      return mgdlOf(store.currentEntry);
    },
    get bgDelta() {
      return glucoseDelta(
        store.currentEntry?.delta,
        mgdlOf(store.currentEntry),
        mgdlOf(store.previousEntry)
      );
    },
    get direction() {
      return store.direction;
    },
    get lastUpdated() {
      return store.currentEntry?.mills ?? null;
    },
    get demoMode() {
      return store.demoMode;
    },
    get status() {
      return statusOf?.(store.currentEntry?.mills);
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
 * `statusOf` gives the fallback source the server's range for a reading; a provided source carries
 * its own.
 */
export function getClockGlucoseSource(
  statusOf?: (mills: number | undefined) => GlucoseStatus | undefined
): ClockGlucoseSource {
  return (
    getContext<ClockGlucoseSource>(CLOCK_GLUCOSE_SOURCE_KEY) ??
    clockGlucoseSourceOf(getRealtimeStore(), statusOf)
  );
}
