import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";

const api = vi.hoisted(() => ({
  getCurrentTherapyState: vi.fn(),
  emptyPage: vi.fn(),
  emptyList: vi.fn(),
  getTrackerDefinitions: vi.fn(() => Promise.resolve([] as unknown[])),
  getActiveTrackerInstances: vi.fn(() => Promise.resolve([] as unknown[])),
  getLegacyFallbacks: vi.fn(() => Promise.resolve({ fallbacks: [], covered: [] } as unknown)),
}));

vi.mock("#lib/api/browser-clients.js", () => ({
  currentTherapyStateClient: () => ({ getCurrentTherapyState: api.getCurrentTherapyState }),
  sensorGlucoseClient: () => ({ getTrusted: api.emptyPage }),
  bolusClient: () => ({ getAll: api.emptyPage }),
  carbIntakeClient: () => ({ getAll: api.emptyPage }),
  bgCheckClient: () => ({ getAll: api.emptyPage }),
  noteClient: () => ({ getAll: api.emptyPage }),
  deviceEventClient: () => ({ getAll: api.emptyPage }),
  basalInjectionClient: () => ({ getAll: api.emptyPage }),
  trackersClient: () => ({
    getDefinitions: api.getTrackerDefinitions,
    getActiveInstances: api.getActiveTrackerInstances,
  }),
  notificationsClient: () => ({ getNotifications: api.emptyList }),
  trackerLegacyFallbacksClient: () => ({ getLegacyFallbacks: api.getLegacyFallbacks }),
}));

vi.mock("svelte-sonner", () => ({
  toast: Object.assign(vi.fn(), {
    success: vi.fn(),
    error: vi.fn(),
    warning: vi.fn(),
    info: vi.fn(),
  }),
}));

const raised = vi.hoisted(() => vi.fn());
vi.mock("./alert-notifications.svelte", () => ({
  raiseAlertNotification: raised,
  closeAlertNotification: vi.fn(),
}));

const clearAlarm = vi.hoisted(() => vi.fn<() => boolean>());
vi.mock("#lib/stores/alarm-state.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/alarm-state.svelte.js")>()),
  clear: clearAlarm,
}));

import { toast } from "svelte-sonner";
import {
  READ_LISTS,
  RECENT_READINGS,
  RealtimeStore,
  loadInitialGlucose,
  sensorGlucoseToEntry,
} from "./realtime-store.svelte";
import { setListRead } from "#lib/test-stubs/test-realtime-store.js";
import { GLUCOSE_WINDOW_HOURS, initialReadWindows } from "./initial-reads";
import { readServerClock } from "./server-clock.svelte";
import type {
  ConnectionInfo,
  StorageEvent,
  SyncProgressEvent,
  TrackerDefinitionUpdateEvent,
  TrackerUpdateEvent,
  WebSocketConnectionStatus,
} from "#lib/websocket/types.js";
import { ApiException } from "@nocturne/api-client";
import {
  SyncPhase,
  LegacyConsumableKind,
  TrackerRealtimeAction,
  type InAppNotificationDto,
  type LegacyCoverageDto,
  type LegacyFallbackDto,
  type LegacyFallbacksDto,
  type SensorGlucose,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
} from "#lib/api/index.js";

/** The realtime/backfill entry points, which the class keeps private. */
interface StoreInternals {
  handleCreate(event: StorageEvent): void;
  handleUpdate(event: StorageEvent): void;
  handleDelete(event: StorageEvent): void;
  performBackfillIfNeeded(force?: boolean): Promise<void>;
  handleDataUpdate(event: { data: unknown[] }): void;
  lastEventReceived: number;
  handleVisibilityChange: (() => void) | null;
  websocketClient: {
    connectionStatus: WebSocketConnectionStatus;
    connect(): void;
    ensureConnected(): void;
    prefetchTicket(): void;
    eventHandlers: {
      connect?: (info: ConnectionInfo) => void;
      disconnect?: (reason: string) => void;
      connect_error?: (error: Error) => void;
      relay_returned?: () => void;
      clear_alarm?: () => void;
      syncProgress?: (event: SyncProgressEvent) => void;
      trackerUpdate?: (event: TrackerUpdateEvent) => void;
      trackerDefinitionUpdate?: (event: TrackerDefinitionUpdateEvent) => void;
      notificationCreated?: (notification: InAppNotificationDto) => void;
      notificationUpdated?: (notification: InAppNotificationDto) => void;
      notificationArchived?: (notification: InAppNotificationDto) => void;
    };
  };
}

type TestStore = StoreInternals &
  Pick<
    RealtimeStore,
    | "connectionUnavailable"
    | "trackerHistoryRevision"
    | "trackerActiveRevision"
    | "connectionPresentation"
    | "currentReservoir"
    | "currentLinkBatteryVoltage"
    | "reservoirMills"
    | "pumpValuesMills"
    | "sensorReadings"
    | "chartThresholds"
    | "entries"
    | "boluses"
    | "notes"
    | "currentEntry"
    | "direction"
    | "syncProgressByConnector"
    | "trackerInstances"
    | "trackerDefinitions"
    | "legacyFallbacks"
    | "legacyCoverage"
    | "carbIntakes"
    | "bgChecks"
    | "deviceEvents"
    | "basalInjections"
    | "treatmentRevision"
    | "statusRevision"
    | "noteTreatmentWrite"
    | "isReady"
    | "currentReadingLoaded"
    | "destroy"
    | "refreshTrackers"
    | "initialize"
    | "inAppNotifications"
    | "removeNotification"
    | "markNotificationsRead"
    | "setShownInBell"
    | "readFailed"
    | "readRefused"
    | "grantedScopes"
    | "lacksRowsSince"
    | "readsLiveData"
    | "awaitsFirstRead"
    | "lastUpdated"
    | "timeSinceReading"
    | "now"
  >;

/** Store instance with an empty socket URL, so nothing connects. */
function makeStore(url = "", shareHost = false): TestStore {
  const store = new RealtimeStore({
    url,
    shareHost,
    reconnectAttempts: 0,
    reconnectDelay: 0,
    maxReconnectDelay: 0,
    pingTimeout: 0,
    pingInterval: 0,
  });
  return store as unknown as TestStore;
}

function fallback(kind: LegacyConsumableKind, ageHours: number): LegacyFallbackDto {
  return { kind, ageHours };
}

function read(
  fallbacks: LegacyFallbackDto[],
  covered: LegacyCoverageDto[] = []
): LegacyFallbacksDto {
  return { fallbacks, covered };
}

function internals(store: TestStore): { readLegacyFallbacks(): Promise<void> } {
  return store as unknown as { readLegacyFallbacks(): Promise<void> };
}

function deviceStatus(id: string): StorageEvent {
  return {
    colName: "devicestatus",
    doc: { _id: id, mills: Date.now(), pump: {} },
  };
}

describe("RealtimeStore connection presentation", () => {
  const info: ConnectionInfo = { clientId: "socket", serverTime: "", version: "" };

  beforeEach(() => {
    vi.useFakeTimers();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.emptyPage.mockResolvedValue({ data: [] });
    api.emptyList.mockResolvedValue([]);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  /** The socket events as the client emits them: status first, then the handler. */
  function connected(store: TestStore): void {
    store.websocketClient.connectionStatus = "connected";
    store.websocketClient.eventHandlers.connect?.(info);
  }

  function dropped(store: TestStore): void {
    store.websocketClient.connectionStatus = "disconnected";
    store.websocketClient.eventHandlers.disconnect?.("transport close");
  }

  /**
   * An initialized store on a page whose visibility the test flips, driving the store's own
   * `visibilitychange` listener.
   */
  async function onPage(): Promise<{ store: TestStore; show(): void; hide(): void }> {
    const page = {
      visibilityState: "visible",
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    };
    vi.stubGlobal("document", page);
    vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
    const store = makeStore();
    await store.initialize();
    const flip = (state: "visible" | "hidden") => {
      page.visibilityState = state;
      store.handleVisibilityChange?.();
    };
    return { store, show: () => flip("visible"), hide: () => flip("hidden") };
  }

  it("bumps the tracker history revision when the page becomes visible again", async () => {
    const { store, hide, show } = await onPage();
    hide();
    expect(store.trackerHistoryRevision).toBe(0);

    show();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.trackerHistoryRevision).toBe(1);

    store.destroy();
  });

  it("waits before presenting a foreground disconnect and clears it on reconnect", async () => {
    const store = makeStore();
    connected(store);
    dropped(store);

    await vi.advanceTimersByTimeAsync(9_999);
    expect(store.connectionUnavailable).toBe(false);
    await vi.advanceTimersByTimeAsync(1);
    expect(store.connectionUnavailable).toBe(true);

    connected(store);
    expect(store.connectionUnavailable).toBe(false);
    store.destroy();
  });

  it("does not present a transient connection error", async () => {
    const store = makeStore();
    store.websocketClient.connectionStatus = "error";
    store.websocketClient.eventHandlers.connect_error?.(new Error("temporary"));
    await vi.advanceTimersByTimeAsync(5_000);
    connected(store);
    await vi.advanceTimersByTimeAsync(10_000);

    expect(store.connectionUnavailable).toBe(false);
    store.destroy();
  });

  it("presents a first connect that keeps failing", async () => {
    const store = makeStore();
    store.websocketClient.connectionStatus = "error";
    store.websocketClient.eventHandlers.connect_error?.(new Error("network down"));
    await vi.advanceTimersByTimeAsync(10_000);

    expect(store.connectionUnavailable).toBe(true);
    expect(toast.warning).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  it.each([
    ["an alarm it showed", true, 1],
    ["no alarm it showed, since another may still sound", false, 0],
  ])("answers an all-clear of %s", (_case, held, toasts) => {
    const store = makeStore();
    clearAlarm.mockReturnValue(held);

    store.websocketClient.eventHandlers.clear_alarm?.();

    expect(clearAlarm).toHaveBeenCalled();
    expect(toast.success).toHaveBeenCalledTimes(toasts);
    store.destroy();
  });

  it("announces the recovery of a first connect it reported as unavailable", async () => {
    const store = makeStore();
    store.websocketClient.connectionStatus = "error";
    store.websocketClient.eventHandlers.connect_error?.(new Error("network down"));
    await vi.advanceTimersByTimeAsync(10_000);

    connected(store);

    expect(toast.success).toHaveBeenCalledTimes(1);
    expect(store.connectionPresentation).toBe("live");
    store.destroy();
  });

  it("shows a reported outage that ends in a denial as not live, not failed", async () => {
    const store = makeStore();
    connected(store);
    dropped(store);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(store.connectionPresentation).toBe("unavailable");

    store.websocketClient.connectionStatus = "unauthorized";

    expect(store.connectionUnavailable).toBe(false);
    expect(store.connectionPresentation).toBe("denied");
    store.destroy();
  });

  it("does not present a disconnect while the page is hidden", async () => {
    const page = {
      visibilityState: "hidden",
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    };
    vi.stubGlobal("document", page);
    const store = makeStore();
    dropped(store);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(store.connectionUnavailable).toBe(false);

    page.visibilityState = "visible";
    dropped(store);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(store.connectionUnavailable).toBe(true);
    store.destroy();
  });

  it("resumes a socket that dropped in a background tab without presenting an error", async () => {
    const { store, show, hide } = await onPage();
    const ensureConnected = vi.spyOn(store.websocketClient, "ensureConnected");
    connected(store);

    hide();
    dropped(store);
    await vi.advanceTimersByTimeAsync(20 * 60_000);
    show();

    expect(ensureConnected).toHaveBeenCalledTimes(1);
    expect(store.connectionUnavailable).toBe(false);
    expect(store.connectionPresentation).toBe("pending");
    await vi.advanceTimersByTimeAsync(5_000);
    connected(store);
    await vi.advanceTimersByTimeAsync(10_000);

    expect(store.connectionUnavailable).toBe(false);
    expect(toast.warning).not.toHaveBeenCalled();
    store.destroy();
  });

  describe("background polling", () => {
    let initial = 0;
    const rangeQueries = () => api.emptyPage.mock.calls.length - initial;
    const hiddenTab = async () => {
      const page = await onPage();
      connected(page.store);
      await vi.advanceTimersByTimeAsync(0);
      initial = api.emptyPage.mock.calls.length;
      page.hide();
      return page;
    };

    it("does not poll while a live socket keeps delivering", async () => {
      const { store } = await hiddenTab();

      for (let minute = 0; minute < 20; minute += 4) {
        store.handleCreate({
          colName: "entries",
          doc: { _id: `e${minute}`, type: "sgv", sgv: 100, mills: Date.now() },
        });
        await vi.advanceTimersByTimeAsync(4 * 60_000);
      }

      expect(rangeQueries()).toBe(0);
      store.destroy();
    });

    it("polls a connected but silent socket once the data is stale", async () => {
      const { store } = await hiddenTab();

      await vi.advanceTimersByTimeAsync(5 * 60_000);
      expect(rangeQueries()).toBe(0);
      await vi.advanceTimersByTimeAsync(60_000);

      expect(rangeQueries()).toBeGreaterThan(0);
      store.destroy();
    });

    it("polls while the socket is down", async () => {
      const { store } = await hiddenTab();
      dropped(store);

      await vi.advanceTimersByTimeAsync(30_000);

      expect(rangeQueries()).toBeGreaterThan(0);
      store.destroy();
    });
  });

  it("presents a resumed tab whose socket stays down", async () => {
    const { store, show, hide } = await onPage();
    connected(store);
    hide();
    dropped(store);
    show();

    await vi.advanceTimersByTimeAsync(10_000);

    expect(store.connectionUnavailable).toBe(true);
    store.destroy();
  });

  it("keeps a reported outage through tab switches, announcing it once", async () => {
    const { store, show, hide } = await onPage();
    connected(store);
    dropped(store);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(store.connectionUnavailable).toBe(true);

    hide();
    show();
    expect(store.connectionUnavailable).toBe(true);
    hide();
    show();
    await vi.advanceTimersByTimeAsync(20_000);

    expect(store.connectionUnavailable).toBe(true);
    expect(toast.warning).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  it("stays quiet on tab focus for a session denied realtime", async () => {
    const { store, show, hide } = await onPage();
    store.websocketClient.connectionStatus = "unauthorized";

    hide();
    show();
    await vi.advanceTimersByTimeAsync(20_000);

    expect(store.connectionUnavailable).toBe(false);
    expect(store.connectionPresentation).toBe("denied");
    expect(toast.warning).not.toHaveBeenCalled();
    store.destroy();
  });
});

describe("RealtimeStore reservoir freshness", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42 });
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  it("refreshes the reservoir after a devicestatus arrives on the realtime channel", async () => {
    const store = makeStore();
    expect(store.currentReservoir).toBeNull();

    store.handleCreate(deviceStatus("ds-1"));
    await vi.advanceTimersByTimeAsync(5_000);

    expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(1);
    expect(store.currentReservoir).toBe(42);

    store.destroy();
  });

  it("refreshes the reservoir and its time after a pump snapshot written natively", async () => {
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42, reservoirMills: 1_000 });
    const store = makeStore();

    store.handleCreate({ colName: "care", recordType: "pumpSnapshot", doc: { id: "p1" } });
    await vi.advanceTimersByTimeAsync(5_000);

    expect(store.currentReservoir).toBe(42);
    expect(store.reservoirMills).toBe(1_000);
    store.destroy();
  });

  it("holds what the sensor last reported, null where it reported nothing", async () => {
    api.getCurrentTherapyState.mockResolvedValue({
      transmitterBatteryPercent: 0,
      transmitterBatteryMills: 1_000,
    });
    const store = makeStore();
    expect(store.sensorReadings).toBeUndefined();

    store.handleCreate(deviceStatus("ds-1"));
    await vi.advanceTimersByTimeAsync(5_000);

    expect(store.sensorReadings).toEqual({
      transmitterBatteryPercent: 0,
      transmitterBatteryMills: 1_000,
      lifeLeftMinutes: null,
      lifeLeftMills: null,
    });
    store.destroy();
  });

  it("clears the reservoir when the pump stops reporting a numeric level", async () => {
    const store = makeStore();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: undefined });

    store.currentReservoir = 12;
    store.handleCreate(deviceStatus("ds-1"));
    await vi.advanceTimersByTimeAsync(5_000);

    expect(store.currentReservoir).toBeNull();

    store.destroy();
  });

  it("absorbs a devicestatus burst into a single refresh", async () => {
    const store = makeStore();

    store.handleCreate(deviceStatus("ds-1"));
    store.handleCreate(deviceStatus("ds-2"));
    await vi.advanceTimersByTimeAsync(1_000);
    store.handleCreate(deviceStatus("ds-3"));
    await vi.advanceTimersByTimeAsync(5_000);

    expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(1);

    // A devicestatus after the pending refresh has fired schedules a fresh one.
    store.handleCreate(deviceStatus("ds-4"));
    await vi.advanceTimersByTimeAsync(5_000);
    expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(2);

    store.destroy();
  });

  it("refreshes the reservoir as part of a backfill", async () => {
    const store = makeStore();

    await store.performBackfillIfNeeded(true);

    expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(1);
    expect(store.currentReservoir).toBe(42);

    store.destroy();
  });

  it("keeps the last reservoir value when the refresh fails", async () => {
    const store = makeStore();
    store.currentReservoir = 30;
    api.getCurrentTherapyState.mockRejectedValue(new Error("offline"));

    await store.performBackfillIfNeeded(true);

    expect(store.currentReservoir).toBe(30);

    store.destroy();
  });
});

describe("RealtimeStore on a share host", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42 });
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  it("reads no therapy state when a devicestatus arrives or on a backfill", async () => {
    const store = makeStore("", true);

    store.handleCreate(deviceStatus("ds-1"));
    await vi.advanceTimersByTimeAsync(5_000);
    await store.performBackfillIfNeeded(true);

    expect(api.getCurrentTherapyState).not.toHaveBeenCalled();
    expect(store.currentReservoir).toBeNull();
    expect(store.chartThresholds).toBeNull();

    store.destroy();
  });
});

describe("RealtimeStore chart thresholds", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  it("keeps the chart thresholds from the therapy state", async () => {
    const thresholds = {
      low: 70,
      high: 180,
      veryLow: 54,
      veryHigh: 250,
      targetLow: 90,
      targetHigh: 140,
    };
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42, thresholds });
    const store = makeStore();
    expect(store.chartThresholds).toBeNull();

    await store.performBackfillIfNeeded(true);

    expect(store.chartThresholds).toEqual(thresholds);

    store.destroy();
  });

  it("keeps the last chart thresholds when the refresh fails", async () => {
    const store = makeStore();
    const thresholds = { low: 70, high: 180 };
    store.chartThresholds = thresholds;
    api.getCurrentTherapyState.mockRejectedValue(new Error("offline"));

    await store.performBackfillIfNeeded(true);

    expect(store.chartThresholds).toBe(thresholds);

    store.destroy();
  });
});

describe("RealtimeStore direction", () => {
  it("passes the reported direction through", () => {
    const store = makeStore();
    store.entries = [{ type: "sgv", mills: 1_000, sgv: 120, direction: "FortyFiveDown" }];

    expect(store.direction).toBe("FortyFiveDown");

    store.destroy();
  });

  it.each([
    ["an entry with no direction", [{ type: "sgv", mills: 1_000, sgv: 120 }]],
    ["an empty direction", [{ type: "sgv", mills: 1_000, sgv: 120, direction: "" }]],
    ["no entries at all", []],
  ])("reports no direction for %s rather than Flat", (_case, entries) => {
    const store = makeStore();
    store.entries = entries;

    expect(store.direction).toBe("");

    store.destroy();
  });
});

describe("RealtimeStore current reading", () => {
  it.each(["mbg", "cal"])("is the newest sgv when a newer %s entry arrives", (type) => {
    const store = makeStore();
    store.entries = [
      { _id: "older-sgv", type: "sgv", sgv: 100, mills: 1_000 },
      {
        _id: "newest-sgv",
        type: "sgv",
        sgv: 130,
        mills: 2_000,
        direction: "SingleUp",
      },
      {
        _id: "meter",
        type,
        mbg: 250,
        mgdl: 250,
        mills: 3_000,
        direction: "DoubleDown",
      },
    ];

    expect(store.currentEntry?._id).toBe("newest-sgv");
    expect(store.direction).toBe("SingleUp");

    store.destroy();
  });
});

describe("RealtimeStore entry create batching", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("coalesces a connector catch-up burst into one entry update", async () => {
    const store = makeStore();

    for (let index = 0; index < 100; index += 1) {
      store.handleCreate({
        colName: "entries",
        doc: {
          _id: `reading-${index}`,
          type: "sgv",
          sgv: 100 + (index % 20),
          mills: 1_000_000 + index,
        },
      });
      await vi.advanceTimersByTimeAsync(2);
    }

    // Preserve the existing duplicate rule when IDs differ but the timestamp
    // and glucose value identify the same reading.
    store.handleCreate({
      colName: "entries",
      doc: {
        _id: "duplicate-reading-42",
        type: "sgv",
        sgv: 102,
        mills: 1_000_042,
      },
    });

    expect(store.entries).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(100);
    expect(store.entries).toHaveLength(100);
    expect(store.entries[0]._id).toBe("reading-99");

    store.destroy();
  });

  it("keeps later creates first when timestamps are equal", async () => {
    const store = makeStore();
    store.entries = [{ _id: "existing", type: "sgv", sgv: 90, mills: 1_000 }];

    store.handleCreate({
      colName: "entries",
      doc: { _id: "first-create", type: "sgv", sgv: 100, mills: 1_000 },
    });
    store.handleCreate({
      colName: "entries",
      doc: { _id: "second-create", type: "sgv", sgv: 110, mills: 1_000 },
    });

    await vi.advanceTimersByTimeAsync(100);

    expect(store.entries.map((entry) => entry._id)).toEqual([
      "second-create",
      "first-create",
      "existing",
    ]);

    store.destroy();
  });
});

describe("RealtimeStore events for a live reading", () => {
  const event = (id: string, sgv: number, mills: number): StorageEvent => ({
    colName: "entries",
    doc: { _id: id, type: "sgv", sgv, mills },
  });

  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("does not add a reading that was deleted right after it was created", async () => {
    const store = makeStore();

    store.handleCreate(event("deleted", 120, 1_000));
    store.handleDelete(event("deleted", 120, 1_000));
    await vi.advanceTimersByTimeAsync(1_000);

    expect(store.entries).toEqual([]);
    store.destroy();
  });

  it("adds an edited reading it does not hold", async () => {
    const store = makeStore();
    store.entries = [{ _id: "held", type: "sgv", sgv: 100, mills: 2_000 }];

    store.handleUpdate(event("older", 150, 1_000));
    await vi.advanceTimersByTimeAsync(1_000);

    expect(store.entries.map((entry) => [entry._id, entry.sgv])).toEqual([
      ["held", 100],
      ["older", 150],
    ]);
    store.destroy();
  });
});

describe("RealtimeStore current reading of two with one time", () => {
  const NOW = Date.parse("2026-10-20T12:00:00Z");
  const older = {
    _id: "f0000000000000000000000f",
    recordId: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f",
    type: "sgv",
    sgv: 100,
    mills: NOW,
  };
  const newer = {
    _id: "0a000000000000000000000a",
    recordId: "0198c2a4-1f3c-7c2d-9e55-6a1b2c3d4e5f",
    type: "sgv",
    sgv: 140,
    mills: NOW,
  };

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it.each([
    ["last", [older, newer]],
    ["first", [newer, older]],
  ])("is the newer record when it arrives %s", async (_, arrival) => {
    const store = makeStore();

    for (const doc of arrival) {
      store.handleDataUpdate({ data: [doc] });
      store.handleCreate({ colName: "entries", doc });
      await vi.advanceTimersByTimeAsync(100);
    }

    expect(store.currentEntry?.sgv).toBe(140);
    store.destroy();
  });

  it("is the newer record when the other one was loaded by a read", () => {
    const store = makeStore();
    store.entries = [
      sensorGlucoseToEntry({
        id: older.recordId,
        legacyApiId: older._id,
        mgdl: older.sgv,
        mills: NOW,
      } as SensorGlucose),
    ];

    store.handleDataUpdate({ data: [newer] });

    expect(store.currentEntry?.sgv).toBe(140);
    store.destroy();
  });
});

describe("RealtimeStore events for a REST-backfilled reading", () => {
  // The store keys a backfilled reading on the id the API serves it under, which is the
  // id the socket names it by.
  const backfilled = () =>
    sensorGlucoseToEntry({
      id: "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f",
      legacyApiId: "0198c2a41f3b7c2d9e556a1b",
      mgdl: 120,
      mills: 1_000,
    } as SensorGlucose);
  const socketDoc = {
    _id: "0198c2a41f3b7c2d9e556a1b",
    type: "sgv",
    sgv: 120,
    mills: 1_000,
  };

  it("removes the reading on delete", () => {
    const store = makeStore();
    store.entries = [backfilled(), { _id: "other", type: "sgv", sgv: 90, mills: 2_000 }];

    store.handleDelete({ colName: "entries", doc: socketDoc });

    expect(store.entries.map((entry) => entry._id)).toEqual(["other"]);
    store.destroy();
  });

  it("replaces the reading on update", () => {
    const store = makeStore();
    store.entries = [backfilled()];

    store.handleUpdate({
      colName: "entries",
      doc: { ...socketDoc, direction: "Flat" },
    });

    expect(store.entries).toHaveLength(1);
    expect(store.entries[0]).toMatchObject({ _id: "0198c2a41f3b7c2d9e556a1b", direction: "Flat" });
    store.destroy();
  });

  it("replaces the reading when the update revises its value", () => {
    const store = makeStore();
    store.entries = [backfilled()];

    store.handleUpdate({ colName: "entries", doc: { ...socketDoc, sgv: 150 } });

    expect(store.entries.map((entry) => [entry._id, entry.sgv])).toEqual([
      ["0198c2a41f3b7c2d9e556a1b", 150],
    ]);
    store.destroy();
  });
});

describe("RealtimeStore events for a reading two uploaders report", () => {
  // Prelude and AAPS each upload the same reading under their own ids; AAPS then
  // revises its value to Prelude's, so the two rows share a reading.
  const prelude = { _id: "prelude-reading", type: "sgv", sgv: 201.8, mills: 1_000 };
  const aaps = { _id: "aaps-reading", type: "sgv", sgv: 202, mills: 1_000 };

  it("updates the row with the update's id, not the other uploader's row with its reading", () => {
    const store = makeStore();
    store.handleDataUpdate({ data: [prelude] });
    store.handleDataUpdate({ data: [aaps] });

    store.handleUpdate({ colName: "entries", doc: { ...aaps, sgv: 201.8 } });

    expect(store.entries.map((entry) => [entry._id, entry.sgv])).toEqual([
      ["prelude-reading", 201.8],
      ["aaps-reading", 201.8],
    ]);
    store.destroy();
  });

  it("deletes only the row with the delete's id", () => {
    const store = makeStore();
    store.entries = [prelude, { ...aaps, sgv: 201.8 }];

    store.handleDelete({ colName: "entries", doc: { ...aaps, sgv: 201.8 } });

    expect(store.entries.map((entry) => entry._id)).toEqual(["prelude-reading"]);
    store.destroy();
  });

  it("leaves both rows when a delete names an id no row holds", () => {
    const store = makeStore();
    store.entries = [prelude, { ...aaps, sgv: 201.8 }];

    store.handleDelete({
      colName: "entries",
      doc: { _id: "unheld", type: "sgv", sgv: 201.8, mills: 1_000 },
    });

    expect(store.entries.map((entry) => entry._id)).toEqual(["prelude-reading", "aaps-reading"]);
    store.destroy();
  });
});

describe("RealtimeStore native record broadcasts", () => {
  const NOW = Date.parse("2026-10-20T12:00:00Z");
  const minutesAgo = (minutes: number) => NOW - minutes * 60_000;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  const care = (recordType: string, doc: object): StorageEvent => ({
    colName: "care",
    recordType,
    doc,
  });

  it("adds a created bolus newest first", () => {
    const store = makeStore();
    store.boluses = [{ id: "older", insulin: 1, mills: minutesAgo(60) }];

    store.handleCreate(care("bolus", { id: "b1", insulin: 2.5, mills: minutesAgo(5) }));

    expect(store.boluses.map((b) => b.id)).toEqual(["b1", "older"]);
    expect(store.boluses[0].insulin).toBe(2.5);
    store.destroy();
  });

  it("replaces an updated bolus by id rather than adding a second copy", () => {
    const store = makeStore();
    store.boluses = [{ id: "b1", insulin: 2.5, mills: minutesAgo(5) }];

    store.handleUpdate(care("bolus", { id: "b1", insulin: 3, mills: minutesAgo(5) }));

    expect(store.boluses).toEqual([{ id: "b1", insulin: 3, mills: minutesAgo(5) }]);
    store.destroy();
  });

  it.each(["create", "update", "delete"] as const)(
    "bumps the treatment revision on a record %s, which an in-place edit gives no other signal of",
    (action) => {
      const store = makeStore();
      store.boluses = [{ id: "b1", insulin: 2.5, mills: minutesAgo(5) }];
      const before = store.treatmentRevision;
      const event = { ...care("bolus", { id: "b1", insulin: 3, mills: minutesAgo(5) }), id: "b1" };

      if (action === "create") store.handleCreate(event);
      else if (action === "update") store.handleUpdate(event);
      else store.handleDelete(event);

      expect(store.treatmentRevision).toBe(before + 1);
      store.destroy();
    }
  );

  it("removes a deleted bolus by the id the delete carries", () => {
    const store = makeStore();
    store.boluses = [
      { id: "b1", insulin: 2.5, mills: minutesAgo(5) },
      { id: "b2", insulin: 1, mills: minutesAgo(10) },
    ];

    store.handleDelete({ colName: "care", recordType: "bolus", id: "b1", doc: {} });

    expect(store.boluses.map((b) => b.id)).toEqual(["b2"]);
    store.destroy();
  });

  it.each([
    "bolus",
    "carbIntake",
    "tempBasal",
    "basalInjection",
    "apsSnapshot",
    "pumpSnapshot",
    "stateSpan",
  ])("bumps the status revision for a create, an update and a delete of a %s", (recordType) => {
    const store = makeStore();
    const event = { colName: "care", recordType, id: "r1", doc: { id: "r1", mills: Date.now() } };

    store.handleCreate(event);
    store.handleUpdate(event);
    store.handleDelete(event);

    expect(store.statusRevision).toBe(3);
    store.destroy();
  });

  it.each(["note", "bgCheck", "deviceEvent", "sensorGlucose"])(
    "leaves the status revision for a %s",
    (recordType) => {
      const store = makeStore();

      store.handleCreate({ colName: "care", recordType, doc: { id: "r1", mills: Date.now() } });

      expect(store.statusRevision).toBe(0);
      store.destroy();
    }
  );

  it("bumps both revisions for a write of the page's own and for a loop or pump snapshot", () => {
    const store = makeStore();

    store.noteTreatmentWrite();
    expect([store.treatmentRevision, store.statusRevision]).toEqual([1, 1]);

    store.handleCreate({ colName: "device", recordType: "apsSnapshot", doc: { id: "a1" } });
    expect([store.treatmentRevision, store.statusRevision]).toEqual([2, 2]);

    store.handleCreate({ colName: "device", recordType: "pumpSnapshot", doc: { id: "p1" } });
    expect([store.treatmentRevision, store.statusRevision]).toEqual([3, 3]);
    store.destroy();
  });

  it("merges each record type into its own array only", () => {
    const store = makeStore();

    store.handleCreate(care("carbIntake", { id: "c1", carbs: 30, mills: minutesAgo(5) }));

    expect(store.carbIntakes.map((c) => c.id)).toEqual(["c1"]);
    expect(store.boluses).toEqual([]);
    store.destroy();
  });

  it("ignores a created record stamped before the store's window", () => {
    const store = makeStore();

    store.handleCreate(care("bolus", { id: "old", insulin: 2, mills: minutesAgo(25 * 60) }));

    expect(store.boluses).toEqual([]);
    store.destroy();
  });

  it("drops a held record an update moves before the store's window", () => {
    const store = makeStore();
    store.boluses = [{ id: "b1", insulin: 2, mills: minutesAgo(5) }];

    store.handleUpdate(care("bolus", { id: "b1", insulin: 2, mills: minutesAgo(25 * 60) }));

    expect(store.boluses).toEqual([]);
    store.destroy();
  });

  it("leaves the arrays alone for a record type the store does not hold", () => {
    const store = makeStore();
    const boluses = store.boluses;

    store.handleCreate({
      colName: "glucose",
      recordType: "sensorGlucose",
      doc: { id: "s1", mgdl: 120, mills: minutesAgo(1) },
    });

    expect(store.boluses).toBe(boluses);
    expect(store.entries).toEqual([]);
    store.destroy();
  });

  it("does not bump the treatment revision for a glucose reading or a record outside the window", () => {
    const store = makeStore();
    const before = store.treatmentRevision;

    store.handleCreate({
      colName: "glucose",
      recordType: "sensorGlucose",
      doc: { id: "s1", mgdl: 120, mills: minutesAgo(1) },
    });
    store.handleCreate(care("bolus", { id: "old", insulin: 1, mills: minutesAgo(60 * 48) }));

    expect(store.treatmentRevision).toBe(before);
    store.destroy();
  });
});

describe("RealtimeStore sync progress", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  function syncEvent(
    connectorId: string,
    phase: SyncProgressEvent["phase"],
    messageType: SyncProgressEvent["messageType"]
  ): SyncProgressEvent {
    return {
      connectorId,
      connectorName: connectorId,
      phase,
      errorMessage: null,
      timestamp: new Date().toISOString(),
      messageType,
      messageParams: null,
    };
  }

  function emit(store: TestStore, event: SyncProgressEvent): void {
    store.websocketClient.eventHandlers.syncProgress?.(event);
  }

  it("holds an in-progress sync on screen indefinitely", () => {
    const store = makeStore();

    emit(store, syncEvent("glooko", SyncPhase.Syncing, "FetchingData"));
    vi.advanceTimersByTime(60_000);

    expect(store.syncProgressByConnector.glooko?.phase).toBe(SyncPhase.Syncing);

    store.destroy();
  });

  it.each([SyncPhase.Completed, SyncPhase.Failed] as const)(
    "clears a %s sync after the linger window",
    (phase) => {
      const store = makeStore();

      emit(store, syncEvent("glooko", SyncPhase.Syncing, "FetchingData"));
      emit(
        store,
        syncEvent("glooko", phase, phase === SyncPhase.Completed ? "SyncComplete" : "SyncFailed")
      );

      // Still visible while the outcome lingers.
      vi.advanceTimersByTime(1_999);
      expect(store.syncProgressByConnector.glooko?.phase).toBe(phase);

      vi.advanceTimersByTime(1);
      expect(store.syncProgressByConnector.glooko).toBeUndefined();

      store.destroy();
    }
  );

  it("keeps a new run that started inside the previous run's linger window", () => {
    const store = makeStore();

    emit(store, syncEvent("glooko", SyncPhase.Completed, "SyncComplete"));
    vi.advanceTimersByTime(1_000);
    emit(store, syncEvent("glooko", SyncPhase.Syncing, "FetchingData"));
    vi.advanceTimersByTime(1_000);

    expect(store.syncProgressByConnector.glooko?.phase).toBe(SyncPhase.Syncing);

    store.destroy();
  });

  it("clears only the connector that finished", () => {
    const store = makeStore();

    emit(store, syncEvent("glooko", SyncPhase.Syncing, "FetchingData"));
    emit(store, syncEvent("dexcom", SyncPhase.Completed, "SyncComplete"));
    vi.advanceTimersByTime(2_000);

    expect(store.syncProgressByConnector.dexcom).toBeUndefined();
    expect(store.syncProgressByConnector.glooko?.phase).toBe(SyncPhase.Syncing);

    store.destroy();
  });
});

describe("RealtimeStore optimistic notification removal", () => {
  const notification = (id: string, readAt?: string): InAppNotificationDto => ({
    id,
    title: id,
    createdAt: "2026-09-21T08:00:00Z",
    readAt,
    shownInBell: true,
    raisedOnDevice: false,
  });

  beforeEach(() => {
    api.emptyList.mockResolvedValue([]);
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  function emit(
    store: TestStore,
    event: "notificationUpdated" | "notificationArchived",
    n: InAppNotificationDto
  ): void {
    store.websocketClient.eventHandlers[event]?.(n);
  }

  it("applies a saved bell switch to every listed notification of its type, including one being removed", () => {
    const store = makeStore();
    store.inAppNotifications = [
      { ...notification("a"), type: "meal_matching.suggested_match" },
      { ...notification("b"), type: "meal_matching.suggested_match" },
      { ...notification("c"), type: "membership.approved" },
    ];
    const removal = store.removeNotification("b");

    store.setShownInBell("meal_matching.suggested_match", false);
    removal.restore();

    expect(Object.fromEntries(store.inAppNotifications.map((n) => [n.id, n.shownInBell]))).toEqual({
      a: false,
      b: false,
      c: true,
    });
    store.destroy();
  });

  it("marks only the notifications the bell shows read, and restores them when that fails", () => {
    const store = makeStore();
    store.inAppNotifications = [
      notification("shown"),
      { ...notification("hidden"), shownInBell: false },
    ];

    const mark = store.markNotificationsRead((n) => n.shownInBell);

    expect(store.inAppNotifications.map((n) => [n.id, Boolean(n.readAt)])).toEqual([
      ["shown", true],
      ["hidden", false],
    ]);
    mark.restore();
    expect(store.inAppNotifications.map((n) => Boolean(n.readAt))).toEqual([false, false]);
    store.destroy();
  });

  it("takes the bell flag of an update sent after a switch is saved in another tab", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a"), notification("b")];

    emit(store, "notificationUpdated", {
      ...notification("a"),
      shownInBell: false,
    });

    expect(Object.fromEntries(store.inAppNotifications.map((n) => [n.id, n.shownInBell]))).toEqual({
      a: false,
      b: true,
    });
    store.destroy();
  });

  it("drops a notification from the list when the archive arrives as the server serializes it", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a"), notification("b")];
    const socket = new Map<string, (data: unknown) => void>();
    const client = store.websocketClient as unknown as {
      socket: {
        on(event: string, handler: (data: unknown) => void): void;
        disconnect(): void;
      };
      setupEventListeners(handshake: { attempt: number; ticketPresented: boolean }): void;
    };
    client.socket = {
      on: (event, handler) => void socket.set(event, handler),
      disconnect: () => {},
    };
    client.setupEventListeners({ attempt: 0, ticketPresented: true });

    socket.get("notificationArchived")?.({
      notification: notification("a"),
      archiveReason: "Expired",
    });

    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["b"]);
    store.destroy();
  });

  it("puts a removed notification back when restored", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a"), notification("b")];

    store.removeNotification("a").restore();

    expect(store.inAppNotifications.map((n) => n.id).sort()).toEqual(["a", "b"]);
    store.destroy();
  });

  it("does not put back a notification whose archive arrived before the failure", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a")];

    const removal = store.removeNotification("a");
    emit(store, "notificationArchived", notification("a"));
    removal.restore();

    expect(store.inAppNotifications).toEqual([]);
    store.destroy();
  });

  it("keeps an update for a notification being removed off the list, and restores that update", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a")];

    const removal = store.removeNotification("a");
    const read = notification("a", "2026-09-21T09:00:00Z");
    emit(store, "notificationUpdated", read);
    expect(store.inAppNotifications).toEqual([]);

    removal.restore();
    expect(store.inAppNotifications).toEqual([read]);
    store.destroy();
  });

  it("keeps a mark-all-read update that lands after the removal settled from listing it again", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a"), notification("b")];

    store.removeNotification("a").settle();
    emit(store, "notificationUpdated", notification("a", "2026-09-21T09:00:00Z"));
    emit(store, "notificationUpdated", notification("b", "2026-09-21T09:00:00Z"));

    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["b"]);
    store.destroy();
  });

  it("lists an update for a notification whose removal was released without an archive", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a")];

    store.removeNotification("a").release();
    emit(store, "notificationUpdated", notification("a", "2026-09-21T09:00:00Z"));

    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["a"]);
    store.destroy();
  });

  it("keeps an update that lands after the archive broadcast from listing the notification again", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a")];

    emit(store, "notificationArchived", notification("a"));
    emit(store, "notificationUpdated", notification("a", "2026-09-21T09:00:00Z"));

    expect(store.inAppNotifications).toEqual([]);
    store.destroy();
  });

  it("lists a notification created again after it was archived", () => {
    const store = makeStore();
    store.inAppNotifications = [notification("a")];

    emit(store, "notificationArchived", notification("a"));
    store.websocketClient.eventHandlers.notificationCreated?.(notification("a"));

    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["a"]);
    store.destroy();
  });

  it("raises a created notification for the scopes the reader has at that time", () => {
    raised.mockClear();
    const store = makeStore();
    let granted = ["alerts.read"];
    store.grantedScopes = () => granted;
    granted = ["alerts.readwrite"];

    store.websocketClient.eventHandlers.notificationCreated?.(notification("a"));

    expect(raised).toHaveBeenCalledExactlyOnceWith(notification("a"), ["alerts.readwrite"]);
    store.destroy();
  });

  it("gives a created notification, pushed without actions, the actions the list serves", async () => {
    const store = makeStore();
    const served = [{ actionId: "ack", label: "mute_for_me" }];
    api.emptyList.mockResolvedValue([{ ...notification("a"), actions: served }]);

    store.websocketClient.eventHandlers.notificationCreated?.({
      ...notification("a"),
      actions: [],
    });

    await vi.waitFor(() => expect(store.inAppNotifications[0]?.actions).toEqual(served));
    store.destroy();
  });

  it.each([
    [
      "on reconnect",
      (s: TestStore) =>
        s.websocketClient.eventHandlers.connect?.({
          clientId: "socket",
          serverTime: "",
          version: "",
        }),
    ],
    [
      "when the relay came back",
      (s: TestStore) => s.websocketClient.eventHandlers.relay_returned?.(),
    ],
  ])(
    "reads the actions of a pushed notification again %s when their read failed",
    async (_name, recover) => {
      vi.spyOn(Math, "random").mockReturnValue(0);
      const store = makeStore();
      const served = [{ actionId: "ack", label: "mute_for_me" }];
      setListRead(store as unknown as RealtimeStore, "notifications", "loaded");
      api.emptyList.mockRejectedValueOnce(new Error("offline"));
      store.websocketClient.eventHandlers.notificationCreated?.({
        ...notification("a"),
        actions: [],
      });
      await vi.waitFor(() => expect(api.emptyList).toHaveBeenCalled());
      await new Promise((resolve) => setTimeout(resolve, 0));
      expect(store.inAppNotifications[0]?.actions).toEqual([]);

      api.emptyList.mockResolvedValue([{ ...notification("a"), actions: served }]);
      recover(store);

      await vi.waitFor(() => expect(store.inAppNotifications[0]?.actions).toEqual(served));
      expect(store.readFailed("notifications")).toBe(false);
      vi.mocked(Math.random).mockRestore();
      store.destroy();
    }
  );

  it("gives a notification waiting on its removal the actions the list serves", async () => {
    const store = makeStore();
    const served = [{ actionId: "dismiss", label: "dismiss" }];
    store.inAppNotifications = [notification("a")];
    api.emptyList.mockResolvedValue([{ ...notification("a"), actions: served }]);

    const removal = store.removeNotification("a");
    store.websocketClient.eventHandlers.notificationCreated?.(notification("b"));
    await new Promise((resolve) => setTimeout(resolve, 0));
    removal.restore();

    expect(store.inAppNotifications.find((n) => n.id === "a")?.actions).toEqual(served);
    store.destroy();
  });

  it("reads the list at most twice for a burst of created notifications in one tick", async () => {
    const store = makeStore();
    const served = [{ actionId: "dismiss", label: "dismiss" }];
    api.emptyList.mockClear();
    api.emptyList.mockImplementation(async () => {
      const listed = store.inAppNotifications.flatMap((n) => (n.id ? [n.id] : []));
      return listed.map((id) => ({ ...notification(id), actions: served }));
    });

    for (const id of ["a", "b", "c", "d", "e"]) {
      store.websocketClient.eventHandlers.notificationCreated?.(notification(id));
    }
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(api.emptyList.mock.calls.length).toBe(2);
    expect(store.inAppNotifications.map((n) => n.actions)).toEqual(Array(5).fill(served));
    store.destroy();
  });

  it("still runs the queued re-read when a read fails", async () => {
    const store = makeStore();
    let expire!: () => void;
    const first = new Promise<never>((_resolve, reject) => {
      expire = () => reject(new DOMException("timed out", "TimeoutError"));
    });
    api.emptyList.mockClear();
    api.emptyList
      .mockReturnValueOnce(first)
      .mockResolvedValue([notification("b"), notification("a")]);

    store.websocketClient.eventHandlers.notificationCreated?.(notification("a"));
    await vi.waitFor(() => expect(api.emptyList).toHaveBeenCalledTimes(1));
    store.websocketClient.eventHandlers.notificationCreated?.(notification("b"));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(api.emptyList).toHaveBeenCalledTimes(1);

    expire();

    await vi.waitFor(() => expect(api.emptyList).toHaveBeenCalledTimes(2));
    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["b", "a"]);
    store.destroy();
  });

  it("keeps a created notification listed when the list cannot be read", async () => {
    const store = makeStore();
    api.emptyList.mockRejectedValue(new Error("offline"));

    store.websocketClient.eventHandlers.notificationCreated?.(notification("a"));
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(api.emptyList).toHaveBeenCalled();
    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["a"]);
    store.destroy();
  });

  it("keeps a notification's served actions when an update arrives without them", () => {
    const store = makeStore();
    const served = [{ actionId: "dismiss", label: "dismiss" }];
    store.inAppNotifications = [{ ...notification("a"), actions: served }];

    emit(store, "notificationUpdated", {
      ...notification("a", "2026-09-21T09:00:00Z"),
      actions: [],
    });

    expect(store.inAppNotifications[0]?.readAt).toBe("2026-09-21T09:00:00Z");
    expect(store.inAppNotifications[0]?.actions).toEqual(served);
    store.destroy();
  });

  it("lists an update for a notification that was never archived", () => {
    const store = makeStore();

    emit(store, "notificationUpdated", notification("c"));

    expect(store.inAppNotifications.map((n) => n.id)).toEqual(["c"]);
    store.destroy();
  });
});

describe("RealtimeStore tracker updates", () => {
  function trackerInstance(
    id: string,
    overrides: Partial<TrackerInstanceDto> = {}
  ): TrackerInstanceDto {
    return {
      id,
      definitionId: "definition-1",
      definitionName: "Infusion Site",
      startedAt: "2026-09-20T08:00:00Z",
      ageHours: 24,
      isActive: true,
      ...overrides,
    };
  }

  function emit(store: TestStore, event: TrackerUpdateEvent): void {
    store.websocketClient.eventHandlers.trackerUpdate?.(event);
  }

  it("applies an ack from another device to the stored instance", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("site"), trackerInstance("sensor")];

    const acked = trackerInstance("site", {
      ageHours: 25,
      lastAckedAt: "2026-09-21T09:00:00Z",
      ackSnoozeMins: 30,
    });
    emit(store, { action: TrackerRealtimeAction.Ack, instance: acked });

    expect(store.trackerInstances).toEqual([acked, trackerInstance("sensor")]);

    store.destroy();
  });

  it("restores a reopened instance without announcing a new start", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("sensor")];
    vi.mocked(toast.info).mockClear();

    emit(store, { action: TrackerRealtimeAction.Reopen, instance: trackerInstance("site") });
    emit(store, { action: TrackerRealtimeAction.Reopen, instance: trackerInstance("site") });

    expect(store.trackerInstances).toEqual([trackerInstance("site"), trackerInstance("sensor")]);
    expect(toast.info).not.toHaveBeenCalled();

    store.destroy();
  });

  it("ignores an ack for an instance it does not hold", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("site")];

    emit(store, { action: TrackerRealtimeAction.Ack, instance: trackerInstance("unknown") });

    expect(store.trackerInstances).toEqual([trackerInstance("site")]);

    store.destroy();
  });

  it("drops a completed instance from the active list", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("site"), trackerInstance("sensor")];

    emit(store, {
      action: TrackerRealtimeAction.Complete,
      instance: trackerInstance("site", {
        completedAt: "2026-09-21T10:00:00Z",
        isActive: false,
      }),
    });

    expect(store.trackerInstances.map((i) => i.id)).toEqual(["sensor"]);

    store.destroy();
  });

  it.each([TrackerRealtimeAction.Complete, TrackerRealtimeAction.Delete])(
    "bumps the history revision on %s only",
    (action) => {
      const store = makeStore();
      store.trackerInstances = [trackerInstance("site")];
      expect(store.trackerHistoryRevision).toBe(0);

      emit(store, { action: TrackerRealtimeAction.Ack, instance: trackerInstance("site") });
      emit(store, { action: TrackerRealtimeAction.Create, instance: trackerInstance("sensor") });
      expect(store.trackerHistoryRevision).toBe(0);

      emit(store, { action, instance: trackerInstance("site") });
      expect(store.trackerHistoryRevision).toBe(1);

      store.destroy();
    }
  );

  it("applies a correction to a running instance and leaves the history", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("site"), trackerInstance("sensor")];

    const corrected = trackerInstance("site", { definitionId: "left", definitionName: "Left" });
    emit(store, { action: TrackerRealtimeAction.Update, instance: corrected });

    expect(store.trackerInstances).toEqual([corrected, trackerInstance("sensor")]);
    expect(store.trackerActiveRevision).toBe(1);
    expect(store.trackerHistoryRevision).toBe(0);

    store.destroy();
  });

  it("re-reads only the history when a completed instance is corrected", () => {
    const store = makeStore();
    store.trackerInstances = [trackerInstance("sensor")];

    emit(store, {
      action: TrackerRealtimeAction.Update,
      instance: trackerInstance("site", { isActive: false, completedAt: "2026-09-21T10:00:00Z" }),
    });

    expect(store.trackerInstances).toEqual([trackerInstance("sensor")]);
    expect(store.trackerActiveRevision).toBe(0);
    expect(store.trackerHistoryRevision).toBe(1);

    store.destroy();
  });

  it.each([
    TrackerRealtimeAction.Create,
    TrackerRealtimeAction.Reopen,
    TrackerRealtimeAction.Ack,
    TrackerRealtimeAction.Complete,
    TrackerRealtimeAction.Delete,
  ])("bumps the active revision on %s", (action) => {
    const store = makeStore();

    emit(store, { action, instance: trackerInstance("site") });

    expect(store.trackerActiveRevision).toBe(1);

    store.destroy();
  });
});

describe("RealtimeStore tracker definition updates", () => {
  const definition = (id: string, name = id): TrackerDefinitionDto => ({ id, name });
  const instance = (
    id: string,
    definitionId: string,
    definitionName = definitionId
  ): TrackerInstanceDto => ({
    id,
    definitionId,
    definitionName,
  });

  beforeEach(() => {
    api.getLegacyFallbacks.mockResolvedValue(read([]));
  });

  afterEach(() => {
    vi.clearAllMocks();
  });

  function emit(store: TestStore, definitionId: string): void {
    store.websocketClient.eventHandlers.trackerDefinitionUpdate?.({ definitionId });
  }

  async function settled(): Promise<void> {
    await new Promise((resolve) => setTimeout(resolve, 0));
  }

  it("carries a renamed definition onto its running instance", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site", "Site")];
    store.trackerInstances = [instance("run", "site", "Site")];
    api.getTrackerDefinitions.mockResolvedValue([definition("site", "Pod")]);
    api.getActiveTrackerInstances.mockResolvedValue([instance("run", "site", "Pod")]);

    emit(store, "site");
    await settled();

    expect(store.trackerDefinitions.map((d) => d.name)).toEqual(["Pod"]);
    expect(store.trackerInstances.map((i) => i.definitionName)).toEqual(["Pod"]);

    store.destroy();
  });

  it("clears the last running instance when it was completed elsewhere", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site")];
    store.trackerInstances = [instance("run", "site")];
    api.getTrackerDefinitions.mockResolvedValue([definition("site")]);
    api.getActiveTrackerInstances.mockResolvedValue([]);

    emit(store, "site");
    await settled();

    expect(store.trackerInstances).toEqual([]);

    store.destroy();
  });

  it("bumps the history revision when a definition update re-reads the trackers", async () => {
    const store = makeStore();
    api.getTrackerDefinitions.mockResolvedValue([definition("site")]);
    api.getActiveTrackerInstances.mockResolvedValue([]);

    emit(store, "site");
    await settled();

    expect(store.trackerHistoryRevision).toBe(1);

    store.destroy();
  });

  it("clears the definitions and instances when the last definition is deleted", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site")];
    store.trackerInstances = [instance("run", "site")];
    api.getTrackerDefinitions.mockResolvedValue([]);
    api.getActiveTrackerInstances.mockResolvedValue([]);

    emit(store, "site");
    await settled();

    expect(store.trackerDefinitions).toEqual([]);
    expect(store.trackerInstances).toEqual([]);

    store.destroy();
  });

  it("keeps only the latest read when two overlap", async () => {
    const store = makeStore();
    let resolveFirst: (value: TrackerDefinitionDto[]) => void = () => {};
    api.getTrackerDefinitions
      .mockReturnValueOnce(
        new Promise<TrackerDefinitionDto[]>((resolve) => (resolveFirst = resolve))
      )
      .mockResolvedValueOnce([definition("sensor")]);
    api.getActiveTrackerInstances.mockResolvedValue([]);

    emit(store, "site");
    emit(store, "sensor");
    await settled();
    resolveFirst([definition("site")]);
    await settled();

    expect(store.trackerDefinitions.map((d) => d.id)).toEqual(["sensor"]);

    store.destroy();
  });

  it("keeps the definitions and instances when the read fails", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site")];
    store.trackerInstances = [instance("run", "site")];
    api.getTrackerDefinitions.mockRejectedValue(new Error("offline"));
    api.getActiveTrackerInstances.mockResolvedValue([]);
    vi.spyOn(console, "error").mockImplementation(() => {});

    emit(store, "site");
    await settled();

    expect(store.trackerDefinitions.map((d) => d.id)).toEqual(["site"]);
    expect(store.trackerInstances.map((i) => i.id)).toEqual(["run"]);

    store.destroy();
  });

  it("applies an earlier read when a later one fails", async () => {
    const store = makeStore();
    let resolveFirst: (value: TrackerDefinitionDto[]) => void = () => {};
    api.getTrackerDefinitions
      .mockReturnValueOnce(
        new Promise<TrackerDefinitionDto[]>((resolve) => (resolveFirst = resolve))
      )
      .mockRejectedValueOnce(new Error("offline"));
    api.getActiveTrackerInstances.mockResolvedValue([]);
    vi.spyOn(console, "error").mockImplementation(() => {});

    emit(store, "site");
    emit(store, "sensor");
    await settled();
    resolveFirst([definition("site")]);
    await settled();

    expect(store.trackerDefinitions.map((d) => d.id)).toEqual(["site"]);

    store.destroy();
  });

  it("reads again when a run completes while a read is in flight", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site")];
    store.trackerInstances = [instance("run", "site")];
    let resolveStale: (value: TrackerInstanceDto[]) => void = () => {};
    api.getTrackerDefinitions.mockResolvedValue([definition("site")]);
    api.getActiveTrackerInstances
      .mockReturnValueOnce(new Promise<TrackerInstanceDto[]>((resolve) => (resolveStale = resolve)))
      .mockResolvedValueOnce([]);

    const refreshing = store.refreshTrackers();
    await settled();
    store.websocketClient.eventHandlers.trackerUpdate?.({
      action: TrackerRealtimeAction.Complete,
      instance: instance("run", "site"),
    });
    resolveStale([instance("run", "site")]);
    await refreshing;

    expect(store.trackerInstances).toEqual([]);
    expect(api.getActiveTrackerInstances).toHaveBeenCalledTimes(2);

    store.destroy();
  });

  it("reads again when a run starts while a read is in flight", async () => {
    const store = makeStore();
    store.trackerDefinitions = [definition("site")];
    let resolveStale: (value: TrackerInstanceDto[]) => void = () => {};
    api.getTrackerDefinitions.mockResolvedValue([definition("site")]);
    api.getActiveTrackerInstances
      .mockReturnValueOnce(new Promise<TrackerInstanceDto[]>((resolve) => (resolveStale = resolve)))
      .mockResolvedValueOnce([instance("run", "site")]);

    const refreshing = store.refreshTrackers();
    await settled();
    store.websocketClient.eventHandlers.trackerUpdate?.({
      action: TrackerRealtimeAction.Create,
      instance: instance("run", "site"),
    });
    resolveStale([]);
    await refreshing;

    expect(store.trackerInstances.map((i) => i.id)).toEqual(["run"]);
    expect(api.getActiveTrackerInstances).toHaveBeenCalledTimes(2);

    store.destroy();
  });

  it("swaps a converted fallback for the tracker it became", async () => {
    const store = makeStore();
    store.legacyFallbacks = [fallback(LegacyConsumableKind.Site, 50)];
    api.getTrackerDefinitions.mockResolvedValue([definition("site")]);
    api.getActiveTrackerInstances.mockResolvedValue([instance("run", "site")]);
    api.getLegacyFallbacks.mockResolvedValue(
      read([], [{ kind: LegacyConsumableKind.Site, definitionIds: ["site"] }])
    );

    emit(store, "site");
    await settled();

    expect(store.legacyFallbacks).toEqual([]);
    expect(store.legacyCoverage).toEqual([
      { kind: LegacyConsumableKind.Site, definitionIds: ["site"] },
    ]);
    expect(store.trackerInstances.map((i) => i.id)).toEqual(["run"]);

    store.destroy();
  });

  it("keeps the definitions and instances when only the fallback read fails", async () => {
    const store = makeStore();
    store.legacyFallbacks = [fallback(LegacyConsumableKind.Site, 50)];
    api.getTrackerDefinitions.mockResolvedValue([definition("site", "Pod")]);
    api.getActiveTrackerInstances.mockResolvedValue([instance("run", "site", "Pod")]);
    api.getLegacyFallbacks.mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});

    emit(store, "site");
    await settled();

    expect(store.trackerDefinitions.map((d) => d.name)).toEqual(["Pod"]);
    expect(store.trackerInstances.map((i) => i.id)).toEqual(["run"]);
    expect(store.legacyFallbacks.map((f) => f.ageHours)).toEqual([50]);

    store.destroy();
  });

  it("keeps a fallback read that started later than the definition update's", async () => {
    const store = makeStore();
    let resolveCombined: (value: LegacyFallbacksDto) => void = () => {};
    api.getLegacyFallbacks
      .mockReturnValueOnce(
        new Promise<LegacyFallbacksDto>((resolve) => (resolveCombined = resolve))
      )
      .mockResolvedValueOnce(read([fallback(LegacyConsumableKind.Sensor, 2)]));

    emit(store, "site");
    void internals(store).readLegacyFallbacks();
    await settled();
    resolveCombined(read([fallback(LegacyConsumableKind.Sensor, 200)]));
    await settled();

    expect(store.legacyFallbacks.map((f) => f.ageHours)).toEqual([2]);

    store.destroy();
  });

  it("applies the definition update's fallbacks when a later fallback read failed", async () => {
    const store = makeStore();
    let resolveCombined: (value: LegacyFallbacksDto) => void = () => {};
    api.getLegacyFallbacks
      .mockReturnValueOnce(
        new Promise<LegacyFallbacksDto>((resolve) => (resolveCombined = resolve))
      )
      .mockRejectedValueOnce(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});

    emit(store, "site");
    void internals(store).readLegacyFallbacks();
    await settled();
    resolveCombined(read([], [{ kind: LegacyConsumableKind.Site, definitionIds: ["site"] }]));
    await settled();

    expect(store.legacyFallbacks).toEqual([]);
    expect(store.legacyCoverage.map((c) => c.kind)).toEqual([LegacyConsumableKind.Site]);

    store.destroy();
  });
});

describe("RealtimeStore legacy fallbacks", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  const deviceEvent = (id: string): StorageEvent => ({
    colName: "care",
    recordType: "deviceEvent",
    doc: { id, mills: Date.now(), eventType: "SiteChange" },
  });

  it("re-reads the fallbacks once after a burst of device events", async () => {
    const store = makeStore();
    store.legacyFallbacks = [fallback(LegacyConsumableKind.Site, 70)];
    api.getLegacyFallbacks.mockResolvedValue(read([fallback(LegacyConsumableKind.Site, 0)]));

    store.handleCreate(deviceEvent("d1"));
    store.handleCreate(deviceEvent("d2"));
    await vi.runOnlyPendingTimersAsync();

    expect(api.getLegacyFallbacks).toHaveBeenCalledTimes(1);
    expect(store.legacyFallbacks.map((f) => f.ageHours)).toEqual([0]);

    store.destroy();
  });

  it("keeps the fallbacks when the read fails", async () => {
    const store = makeStore();
    store.legacyFallbacks = [fallback(LegacyConsumableKind.Site, 70)];
    api.getLegacyFallbacks.mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});

    store.handleCreate(deviceEvent("d1"));
    await vi.runOnlyPendingTimersAsync();

    expect(store.legacyFallbacks.map((f) => f.ageHours)).toEqual([70]);

    store.destroy();
  });

  it("drops a pending fallback re-read on destroy", async () => {
    const store = makeStore();

    store.handleCreate(deviceEvent("d1"));
    store.destroy();
    await vi.runOnlyPendingTimersAsync();

    expect(api.getLegacyFallbacks).not.toHaveBeenCalled();
  });

  it("re-reads the fallbacks at once when a run of a new definition starts", async () => {
    const store = makeStore();
    store.legacyFallbacks = [fallback(LegacyConsumableKind.Site, 70)];
    api.getLegacyFallbacks.mockResolvedValue(read([]));

    store.websocketClient.eventHandlers.trackerUpdate?.({
      action: TrackerRealtimeAction.Create,
      instance: { id: "run", definitionId: "site", definitionName: "Infusion Site" },
    });
    await vi.advanceTimersByTimeAsync(0);

    expect(store.legacyFallbacks).toEqual([]);

    store.destroy();
  });

  it("leaves a restarted run of a known definition to the device event's re-read", async () => {
    const store = makeStore();
    store.trackerDefinitions = [{ id: "site", name: "Infusion Site" }];

    store.websocketClient.eventHandlers.trackerUpdate?.({
      action: TrackerRealtimeAction.Create,
      instance: { id: "run", definitionId: "site", definitionName: "Infusion Site" },
    });
    await vi.advanceTimersByTimeAsync(0);

    expect(api.getLegacyFallbacks).not.toHaveBeenCalled();

    store.destroy();
  });

  it("re-reads the trackers and fallbacks on a reconnection, not on the first connect", async () => {
    const store = makeStore();
    api.emptyPage.mockResolvedValue({ data: [] });
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    const info: ConnectionInfo = { clientId: "socket", serverTime: "", version: "" };

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);
    expect(api.getTrackerDefinitions).not.toHaveBeenCalled();

    api.getTrackerDefinitions.mockResolvedValue([{ id: "site", name: "Site" }]);
    api.getLegacyFallbacks.mockResolvedValue(read([fallback(LegacyConsumableKind.Sensor, 3)]));
    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);

    expect(store.trackerDefinitions.map((d) => d.id)).toEqual(["site"]);
    expect(store.legacyFallbacks.map((f) => f.kind)).toEqual([LegacyConsumableKind.Sensor]);

    store.destroy();
  });

  it("bumps the history revision on a reconnection, not on the first connect", async () => {
    const store = makeStore();
    api.emptyPage.mockResolvedValue({ data: [] });
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    const info: ConnectionInfo = { clientId: "socket", serverTime: "", version: "" };

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);
    expect(store.trackerHistoryRevision).toBe(0);

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);

    expect(store.trackerHistoryRevision).toBe(1);

    store.destroy();
  });

  it("bumps what the pills and charts follow on a reconnection, not on the first connect", async () => {
    const store = makeStore();
    api.emptyPage.mockResolvedValue({ data: [] });
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    const info: ConnectionInfo = { clientId: "socket", serverTime: "", version: "" };

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);
    expect([store.statusRevision, store.treatmentRevision]).toEqual([0, 0]);

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);
    expect([store.statusRevision, store.treatmentRevision]).toEqual([1, 1]);

    store.destroy();
  });

  it("does not re-read the trackers on a backfill alone", async () => {
    const store = makeStore();
    api.emptyPage.mockResolvedValue({ data: [] });
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });

    await store.performBackfillIfNeeded(true);

    expect(api.getTrackerDefinitions).not.toHaveBeenCalled();
    expect(api.getLegacyFallbacks).not.toHaveBeenCalled();

    store.destroy();
  });
});

describe("RealtimeStore merging", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  it("keeps a reading already held under another id, and adds only the new one", async () => {
    const store = makeStore();
    store.entries = [{ _id: "socket-id", type: "sgv", sgv: 120, mills: 1_000 }];

    store.handleDataUpdate({
      data: [
        { _id: "uuid-id", type: "sgv", sgv: 120, mills: 1_000 },
        { _id: "socket-id", type: "sgv", sgv: 99, mills: 2_000 },
        { _id: "fresh", type: "sgv", sgv: 130, mills: 3_000 },
        { _id: "fresh", type: "sgv", sgv: 130, mills: 3_000 },
      ],
    });

    expect(store.entries.map((entry) => entry._id)).toEqual(["fresh", "socket-id"]);
    store.destroy();
  });

  it("backfills only boluses it does not already hold", async () => {
    const store = makeStore();
    const now = Date.now();
    store.boluses = [{ id: "b1", mills: now - 1_000 }] as typeof store.boluses;
    const pages = [
      { id: "b1", mills: now - 1_000 },
      { id: "b2", mills: now - 500 },
    ];
    api.emptyPage.mockImplementation(async (_from, _to, limit) => ({
      data: limit === 500 ? pages : [],
    }));

    await store.performBackfillIfNeeded(true);

    expect(store.boluses.map((bolus) => bolus.id)).toEqual(["b2", "b1"]);
    store.destroy();
  });
});

describe("RealtimeStore capped merging", () => {
  const BASE = Date.parse("2026-10-20T12:00:00Z");

  /** `count` rows, `row(0)` the newest, a second apart. */
  const rows = <T>(count: number, row: (i: number, mills: number) => T): T[] =>
    Array.from({ length: count }, (_, i) => row(i, BASE - i * 1_000));
  const care = (i: number, mills: number) => ({ id: `r${i}`, mills });
  const reading = (i: number, mills: number) => ({ id: `s${i}`, mills, mgdl: 100 + (i % 50) });
  /** The ids of rows `from` to `to` of a newest-first run. */
  const ids = (prefix: string, from: number, to: number) =>
    Array.from({ length: to - from }, (_, i) => `${prefix}${from + i}`);

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(BASE);
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.emptyList.mockResolvedValue([]);
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
    api.emptyPage.mockReset();
  });

  async function start(): Promise<TestStore> {
    const store = makeStore("http://localhost");
    store.websocketClient.connect = vi.fn();
    store.websocketClient.prefetchTicket = vi.fn();
    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;
    return store;
  }

  describe("on the first read", () => {
    it("keeps the newest 500 of a care list that returns more, in the order the server sent", async () => {
      const served = rows(600, care);
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 500 ? [...served].reverse() : [] })
      );
      const store = await start();

      expect(store.boluses.map((bolus) => bolus.id)).toEqual(ids("r", 0, 500));
      store.destroy();
    });

    it("keeps the newest 1000 of the readings", async () => {
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 1000 ? rows(1100, reading).reverse() : [] })
      );
      const store = await start();

      expect(store.entries).toHaveLength(1000);
      expect(store.entries[0].mills).toBe(BASE);
      expect(store.entries[999].mills).toBe(BASE - 999_000);
      store.destroy();
    });
  });

  describe("in a backfill", () => {
    /** A store whose lists have had their first answer, which is not counted as missed data. */
    async function started(): Promise<TestStore> {
      const store = makeStore();
      await store.performBackfillIfNeeded(true);
      return store;
    }

    const heldAt = (count: number, offset: number) =>
      rows(count, (i, mills) => ({ id: `h${i}`, mills: mills - offset }));

    /**
     * Answers a read as the server does: the newest `limit` of the `stored` rows in its period,
     * which is open at an end the read does not name.
     */
    const servedFrom =
      (stored: () => { mills: number }[], cap: number) =>
      (from: unknown, to: unknown, limit: number) =>
        Promise.resolve({
          data: stored()
            .filter(
              ({ mills }) =>
                limit === cap &&
                !(mills < Date.parse(String(from))) &&
                !(mills > Date.parse(String(to)))
            )
            .slice(0, limit),
        });

    it("keeps the newest 500 of a care list, dropping the oldest held rows", async () => {
      let stored = heldAt(500, 10_000);
      api.emptyPage.mockImplementation(servedFrom(() => stored, 500));
      const store = await started();
      stored = [...rows(10, (i, mills) => ({ id: `n${i}`, mills })), ...stored];

      await store.performBackfillIfNeeded(true);

      expect(store.boluses).toHaveLength(500);
      expect(store.boluses.slice(0, 10).map((bolus) => bolus.id)).toEqual(ids("n", 0, 10));
      expect(store.boluses[499].id).toBe("h489");
      store.destroy();
    });

    it("keeps the newest 1000 of the readings", async () => {
      let stored = rows(1000, (i, mills) => ({ id: `h${i}`, mills: mills - 10_000, mgdl: 100 }));
      api.emptyPage.mockImplementation(servedFrom(() => stored, 1000));
      const store = await started();
      stored = [...rows(10, reading), ...stored];

      await store.performBackfillIfNeeded(true);

      expect(store.entries).toHaveLength(1000);
      expect(store.entries[0].mills).toBe(BASE);
      expect(store.entries[999].mills).toBe(BASE - 10_000 - 989_000);
      store.destroy();
    });

    it("counts the rows it added, not the rows the cap dropped", async () => {
      const store = await started();
      store.boluses = heldAt(500, 10_000) as typeof store.boluses;
      api.emptyPage
        .mockResolvedValueOnce({ data: [] })
        .mockResolvedValueOnce({ data: rows(3, (i, mills) => ({ id: `n${i}`, mills })) });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).toHaveBeenCalledWith("Synced 3 missed data points");
      store.destroy();
    });

    it("counts every list's new rows and holds them in that list", async () => {
      const store = await started();
      const some = (count: number, prefix: string) =>
        rows(count, (i, mills) => ({ id: `${prefix}${i}`, mills, mgdl: 100 + i }));
      api.emptyPage
        .mockResolvedValueOnce({ data: some(1, "e") })
        .mockResolvedValueOnce({ data: some(2, "b") })
        .mockResolvedValueOnce({ data: some(3, "c") })
        .mockResolvedValueOnce({ data: some(4, "g") })
        .mockResolvedValueOnce({ data: some(5, "n") })
        .mockResolvedValueOnce({ data: some(6, "d") })
        .mockResolvedValueOnce({ data: some(7, "i") });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).toHaveBeenCalledWith("Synced 28 missed data points");
      expect(store.entries).toHaveLength(1);
      expect(store.boluses).toHaveLength(2);
      expect(store.carbIntakes).toHaveLength(3);
      expect(store.bgChecks).toHaveLength(4);
      expect(store.notes).toHaveLength(5);
      expect(store.deviceEvents).toHaveLength(6);
      expect(store.basalInjections).toHaveLength(7);
      store.destroy();
    });

    it("reads a readings page without rows as none", async () => {
      const store = makeStore();
      api.emptyPage.mockResolvedValue({});

      await store.performBackfillIfNeeded(true);

      expect(store.entries).toEqual([]);
      expect(toast.error).not.toHaveBeenCalled();
      store.destroy();
    });

    it("says nothing was synced when every row is already held", async () => {
      const store = await started();
      const held = heldAt(5, 0);
      store.boluses = held as typeof store.boluses;
      api.emptyPage.mockResolvedValueOnce({ data: [] }).mockResolvedValueOnce({ data: held });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).not.toHaveBeenCalled();
      store.destroy();
    });
  });

  describe("on a live update", () => {
    it("keeps the newest 1000 of the readings a push brings", () => {
      const store = makeStore();
      store.entries = rows(1000, (i, mills) => ({ _id: `h${i}`, type: "sgv", sgv: 100, mills }));

      store.handleDataUpdate({
        data: [{ _id: "new", type: "sgv", sgv: 101, mills: BASE + 1_000 }],
      });

      expect(store.entries).toHaveLength(1000);
      expect(store.entries[0]._id).toBe("new");
      expect(store.entries[999]._id).toBe("h998");
      store.destroy();
    });

    it("keeps the newest 1000 of the readings a created batch brings", async () => {
      const store = makeStore();
      store.entries = rows(1000, (i, mills) => ({ _id: `h${i}`, type: "sgv", sgv: 100, mills }));

      store.handleCreate({
        colName: "entries",
        doc: { _id: "new", type: "sgv", sgv: 101, mills: BASE + 1_000 },
      });
      await vi.advanceTimersByTimeAsync(100);

      expect(store.entries).toHaveLength(1000);
      expect(store.entries[0]._id).toBe("new");
      expect(store.entries[999]._id).toBe("h998");
      store.destroy();
    });

    it("keeps the newest 100 of the device statuses", () => {
      const store = makeStore() as TestStore & { deviceStatuses: { _id?: string }[] };
      store.deviceStatuses = rows(100, (i, mills) => ({ _id: `h${i}`, mills }));

      store.handleCreate({
        colName: "devicestatus",
        doc: { _id: "new", mills: BASE + 1_000, pump: {} },
      });

      expect(store.deviceStatuses).toHaveLength(100);
      expect(store.deviceStatuses[0]._id).toBe("new");
      expect(store.deviceStatuses[99]._id).toBe("h98");
      store.destroy();
    });
  });
});

describe("RealtimeStore backfill", () => {
  const NOW = Date.parse("2026-10-20T12:00:00Z");
  const MINUTE = 60_000;
  const CARE_LISTS = [
    "boluses",
    "carbIntakes",
    "bgChecks",
    "notes",
    "deviceEvents",
    "basalInjections",
  ] as const;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    vi.spyOn(console, "error").mockImplementation(() => {});
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.emptyList.mockResolvedValue([]);
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.mocked(console.error).mockRestore();
    vi.clearAllMocks();
    api.emptyPage.mockReset();
  });

  async function start(): Promise<TestStore> {
    const store = makeStore("http://localhost");
    store.websocketClient.connect = vi.fn();
    store.websocketClient.prefetchTicket = vi.fn();
    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;
    api.emptyPage.mockClear();
    return store;
  }

  /** Fails the next bolus read, the first care read a backfill starts, and answers the rest. */
  function failNextBolusRead(rows: () => unknown[] = () => []): void {
    let careReads = 0;
    api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
      limit === 500 && careReads++ === 0
        ? Promise.reject(new Error("offline"))
        : Promise.resolve({ data: rows() })
    );
  }

  /** The `from` of each care list's read in the latest backfill, in minutes before now. */
  function careReadsFrom(): Record<(typeof CARE_LISTS)[number], number> {
    const calls = api.emptyPage.mock.calls
      .filter(([, , limit]) => limit === 500)
      .slice(-CARE_LISTS.length);
    return Object.fromEntries(
      CARE_LISTS.map((list, i) => [list, (Date.now() - Date.parse(calls[i][0])) / MINUTE])
    ) as Record<(typeof CARE_LISTS)[number], number>;
  }

  const backfills = () =>
    api.emptyPage.mock.calls.filter(([, , limit]) => limit === 500).length / CARE_LISTS.length;

  const event = (recordType: string, id: string): StorageEvent => ({
    colName: "care",
    recordType,
    doc: { id, mills: Date.now() },
  });

  it.each([
    ["legacy treatments create", { colName: "treatments", doc: { _id: "t1", mills: NOW } }],
    ["unheld tempBasal create", event("tempBasal", "tb")],
    ["unheld sensorGlucose create", event("sensorGlucose", "s")],
  ] as [string, StorageEvent][])("counts a %s as a sign the store is live", async (_name, live) => {
    const store = makeStore();
    store.lastEventReceived = NOW - 10 * MINUTE;

    store.handleCreate(live);
    await store.performBackfillIfNeeded();

    expect(store.lastEventReceived).toBe(NOW);
    expect(api.emptyPage).not.toHaveBeenCalled();
    store.destroy();
  });

  it("reads a failed list again from where its gap starts, and the others from their own reads", async () => {
    const stored = [{ id: "first", mills: NOW }];
    api.emptyPage.mockImplementation(async () => ({ data: stored }));
    const store = await start();
    vi.setSystemTime(NOW + 120 * MINUTE);
    stored.push({ id: "second", mills: Date.now() }, { id: "live", mills: Date.now() });
    failNextBolusRead(() => stored);
    await store.performBackfillIfNeeded(true);
    expect(store.readFailed("boluses")).toBe(true);
    store.handleCreate(event("bolus", "live"));
    vi.setSystemTime(NOW + 130 * MINUTE);
    expect(store.lacksRowsSince(0, "boluses")).toBe(true);
    expect(
      store.lacksRowsSince(0, "carbIntakes", "bgChecks", "notes", "deviceEvents", "basalInjections")
    ).toBe(false);
    expect(store.lacksRowsSince(0, "carbIntakes", "boluses")).toBe(true);

    await store.performBackfillIfNeeded(true);

    expect(careReadsFrom()).toEqual({
      boluses: 132,
      carbIntakes: 12,
      bgChecks: 12,
      notes: 12,
      deviceEvents: 12,
      basalInjections: 12,
    });
    expect(store.readFailed("boluses")).toBe(false);
    expect(store.lacksRowsSince(0, "boluses")).toBe(false);
    store.destroy();
  });

  it("has no time of a last reading while it holds none", async () => {
    const store = makeStore();
    expect([store.lastUpdated, store.timeSinceReading]).toEqual([null, ""]);

    store.handleCreate({
      colName: "entries",
      doc: { _id: "a", type: "sgv", sgv: 100, mills: NOW - MINUTE },
    });
    await vi.advanceTimersByTimeAsync(100);

    expect(store.lastUpdated).toBe(NOW - MINUTE);
    store.destroy();
  });

  it("gives the age of the last reading by the server's clock", async () => {
    const store = makeStore();
    store.now = NOW;
    store.handleCreate({
      colName: "entries",
      doc: { _id: "a", type: "sgv", sgv: 100, mills: NOW + 8 * MINUTE },
    });
    await vi.advanceTimersByTimeAsync(100);
    const asked = Date.now();
    readServerClock(asked + 10 * MINUTE, asked);

    expect(store.timeSinceReading).toBe("2m ago");

    const reset = Date.now();
    readServerClock(reset, reset);
    store.destroy();
  });

  describe("the end of a gap", () => {
    /** A visible page, whose bolus read just failed and whose feed then brought an event. */
    async function withKnownEnd() {
      const page = {
        visibilityState: "visible",
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      };
      vi.stubGlobal("document", page);
      vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
      const store = await start();
      api.emptyPage.mockRejectedValue(new Error("offline"));
      await vi.advanceTimersByTimeAsync(5_000);
      await store.performBackfillIfNeeded(true);
      const missedAt = Date.now();
      expect(store.lacksRowsSince(missedAt, "boluses")).toBe(true);
      store.handleCreate(event("note", "n1"));
      expect(store.lacksRowsSince(missedAt - 1, "boluses")).toBe(true);
      expect(store.lacksRowsSince(missedAt, "boluses")).toBe(false);
      return { store, page, missedAt };
    }

    it("is the missed read while the page runs and events arrive", async () => {
      const { store, missedAt } = await withKnownEnd();

      await vi.advanceTimersByTimeAsync(20_000);
      store.handleCreate(event("note", "n2"));

      expect(store.lacksRowsSince(missedAt, "boluses")).toBe(false);
      store.destroy();
    });

    it.each([
      ["the socket is lost", (s: TestStore) => s.websocketClient.eventHandlers.disconnect?.("")],
      ["the relay was away", (s: TestStore) => s.websocketClient.eventHandlers.relay_returned?.()],
      [
        "the page is hidden",
        (s: TestStore, page: { visibilityState: string }) => {
          page.visibilityState = "hidden";
          s.handleVisibilityChange?.();
        },
      ],
    ] as [string, (s: TestStore, page: { visibilityState: string }) => void][])(
      "is unknown once %s, whatever arrives after",
      async (_name, lose) => {
        const { store, page, missedAt } = await withKnownEnd();

        lose(store, page);
        store.handleCreate(event("note", "n2"));

        expect(store.lacksRowsSince(missedAt, "boluses")).toBe(true);
        store.destroy();
      }
    );

    it("is unknown after five minutes with no event", async () => {
      const { store, missedAt } = await withKnownEnd();

      store.lastEventReceived = Date.now() - 5 * MINUTE;
      await vi.advanceTimersByTimeAsync(1_000);

      expect(store.lacksRowsSince(missedAt, "boluses")).toBe(true);
      store.destroy();
    });

    it.each([
      ["the next tick", () => vi.advanceTimersByTimeAsync(1_000)],
      ["the next event", async (s: TestStore) => s.handleCreate(event("note", "n2"))],
    ])("is unknown after a sleep of 7 hours, from %s on", async (_name, wake) => {
      const { store } = await withKnownEnd();

      vi.setSystemTime(Date.now() + 7 * 60 * MINUTE);
      await wake(store);

      expect(store.lacksRowsSince(Date.now() - 6 * 60 * MINUTE, "boluses")).toBe(true);
      store.destroy();
    });

    it("is unknown for a refused list 7 hours later, with events all along", async () => {
      const store = await start();
      api.emptyPage.mockRejectedValue(new ApiException("Refused", 403, "", {}, null));
      await store.performBackfillIfNeeded(true);

      store.handleCreate(event("note", "n1"));
      vi.setSystemTime(NOW + 7 * 60 * MINUTE);
      store.handleCreate(event("note", "n2"));

      expect(store.lacksRowsSince(Date.now() - 6 * 60 * MINUTE, "carbIntakes")).toBe(true);
      store.destroy();
    });
  });

  describe("how far back it reads", () => {
    const connect = (store: TestStore) =>
      store.websocketClient.eventHandlers.connect?.({
        clientId: "socket",
        serverTime: "",
        version: "",
      });

    /** A store on a page the test hides and shows, whose lists have read up to now. */
    async function startOnPage() {
      api.emptyPage.mockImplementation(async () => ({
        data: [{ id: "row", mgdl: 100, mills: NOW }],
      }));
      const page = {
        visibilityState: "visible",
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      };
      vi.stubGlobal("document", page);
      vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
      const store = await start();
      store.websocketClient.ensureConnected = vi.fn();
      const flip = async (state: "visible" | "hidden") => {
        page.visibilityState = state;
        store.handleVisibilityChange?.();
        await vi.advanceTimersByTimeAsync(0);
      };
      return { store, flip };
    }

    it("takes what follows the last read on the first connect", async () => {
      const { store } = await startOnPage();

      connect(store);
      await vi.advanceTimersByTimeAsync(0);

      expect(careReadsFrom().boluses).toBe(2);
      store.destroy();
    });

    it("takes the whole day on a first connect long after the starting reads", async () => {
      const { store } = await startOnPage();
      vi.setSystemTime(NOW + 6 * MINUTE);

      connect(store);
      await vi.advanceTimersByTimeAsync(0);

      expect(careReadsFrom().boluses).toBe(24 * 60);
      expect([store.statusRevision, store.treatmentRevision]).toEqual([1, 1]);
      store.destroy();
    });

    it("takes the whole day on a reconnect", async () => {
      const { store } = await startOnPage();
      connect(store);
      await vi.advanceTimersByTimeAsync(0);

      connect(store);
      await vi.advanceTimersByTimeAsync(0);

      expect(careReadsFrom().boluses).toBe(24 * 60);
      store.destroy();
    });

    it("takes the whole day, and the trackers, once within seconds after the relay came back", async () => {
      const { store } = await startOnPage();
      connect(store);
      await vi.advanceTimersByTimeAsync(0);
      const { treatmentRevision, statusRevision, trackerActiveRevision } = store;

      api.emptyPage.mockClear();
      vi.spyOn(Math, "random").mockReturnValue(0.5);

      store.websocketClient.eventHandlers.relay_returned?.();
      await vi.advanceTimersByTimeAsync(1_000);
      store.websocketClient.eventHandlers.relay_returned?.();
      expect(api.emptyPage).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(500);

      expect(careReadsFrom().boluses).toBe(24 * 60);
      expect(store.treatmentRevision).toBeGreaterThan(treatmentRevision);
      expect(store.statusRevision).toBeGreaterThan(statusRevision);
      expect(store.trackerActiveRevision).toBeGreaterThan(trackerActiveRevision);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(api.emptyPage.mock.calls.filter(([, , limit]) => limit === 500)).toHaveLength(6);

      store.websocketClient.eventHandlers.relay_returned?.();
      await vi.advanceTimersByTimeAsync(5_000);
      expect(api.emptyPage.mock.calls.filter(([, , limit]) => limit === 500)).toHaveLength(12);

      store.websocketClient.eventHandlers.relay_returned?.();
      store.destroy();
      await vi.advanceTimersByTimeAsync(5_000);
      expect(api.emptyPage.mock.calls.filter(([, , limit]) => limit === 500)).toHaveLength(12);
      vi.mocked(Math.random).mockRestore();
    });

    it("reads notifications again when the relay came back after their read failed", async () => {
      const { store } = await startOnPage();
      setListRead(store as unknown as RealtimeStore, "notifications", "failed");

      store.websocketClient.eventHandlers.relay_returned?.();
      await vi.advanceTimersByTimeAsync(3_000);

      expect(store.readFailed("notifications")).toBe(false);
      store.destroy();
    });

    it.each([
      ["what follows the last read", 1, 3],
      ["the whole day", 6, 24 * 60],
    ])("takes %s when the page was hidden for %i minutes", async (_name, minutes, from) => {
      const { store, flip } = await startOnPage();
      await flip("hidden");
      vi.setSystemTime(NOW + minutes * MINUTE);

      await flip("visible");

      expect(careReadsFrom().boluses).toBe(from);
      store.destroy();
    });
  });

  it("reads the whole day at once, for that list alone, when a held row is missing", async () => {
    let mills = NOW;
    api.emptyPage.mockImplementation(async (from: unknown, _to: unknown, limit: number) => ({
      data: limit === 500 && mills >= Date.parse(String(from)) ? [{ id: "b1", mills }] : [],
    }));
    const store = await start();
    for (const list of CARE_LISTS.slice(1)) store[list] = [];
    mills = NOW - 60 * MINUTE;

    await store.performBackfillIfNeeded(true);

    const from = api.emptyPage.mock.calls
      .filter(([, , limit]) => limit === 500)
      .map(([start]) => (NOW - Date.parse(start)) / MINUTE);
    expect(from).toEqual([...CARE_LISTS.map(() => 2), 24 * 60]);
    expect(store.boluses).toEqual([{ id: "b1", mills }]);
    store.destroy();
  });

  it("does not bring back a deleted reading when the next one arrives", async () => {
    const store = await start();
    const arrives = (id: string, sgv: number) =>
      store.handleCreate({
        colName: "entries",
        doc: { _id: id, type: "sgv", sgv, mills: Date.now() },
      });
    arrives("deleted", 120);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(store.entries.map((entry) => entry._id)).toEqual(["deleted"]);

    await store.performBackfillIfNeeded(true);
    expect(store.entries).toEqual([]);
    arrives("next", 130);
    await vi.advanceTimersByTimeAsync(1_000);

    expect(store.entries.map((entry) => entry._id)).toEqual(["next"]);
    store.destroy();
  });

  describe("a delete of too many readings to name", () => {
    const old = { id: "old", legacyApiId: "old", mgdl: 90, mills: NOW - 20 * 60 * MINUTE };
    const kept = { id: "kept", legacyApiId: "kept", mgdl: 110, mills: NOW - 10 * MINUTE };
    const current = { id: "wrong", legacyApiId: "wrong", mgdl: 300, mills: NOW };

    /** Serves the readings `served` holds at the time, within the period asked for. */
    function serve() {
      const served = { rows: [current, kept, old] };
      api.emptyPage.mockImplementation(async (from: unknown, _to: unknown, limit: number) => ({
        data:
          limit === 1000
            ? served.rows.filter(({ mills }) => mills >= Date.parse(String(from)))
            : [],
      }));
      return served;
    }

    /** The event as the bridge sends it on, which puts the payload in `doc`. */
    const bulkDelete = (colName = "entries"): StorageEvent => ({
      colName,
      deletedCount: 900,
      doc: { colName, deletedCount: 900 },
    });

    const glucoseReads = () =>
      api.emptyPage.mock.calls.filter(([, , limit]) => limit === 1000).length;

    async function startHolding() {
      const served = serve();
      const store = await start();
      store.handleCreate({ colName: "entries", doc: { _id: "old", type: "sgv", ...sgvOf(old) } });
      await vi.advanceTimersByTimeAsync(100);
      return { served, store };
    }

    const sgvOf = ({ mgdl, mills }: { mgdl: number; mills: number }) => ({ sgv: mgdl, mills });

    it("reads the whole period again, once for a burst", async () => {
      const { served, store } = await startHolding();
      expect(store.currentEntry?.sgv).toBe(300);
      expect(store.entries.map((entry) => entry._id)).toContain("old");
      const reads = glucoseReads();
      const { treatmentRevision } = store;

      served.rows = [kept];
      store.handleDelete(bulkDelete());
      await vi.advanceTimersByTimeAsync(500);
      store.handleDelete(bulkDelete());
      await vi.advanceTimersByTimeAsync(10_000);

      expect(store.entries.map((entry) => entry._id)).toEqual(["kept"]);
      expect(store.currentEntry?.sgv).toBe(110);
      expect(glucoseReads()).toBe(reads + 1);
      expect(store.treatmentRevision).toBe(treatmentRevision + 1);
      store.destroy();
    });

    it("shows the newest reading left, however old, when the current one is gone", async () => {
      const { served, store } = await startHolding();
      const older = { ...kept, id: "older", legacyApiId: "older", mills: NOW - 72 * 60 * MINUTE };
      api.emptyPage.mockImplementation(async (from: unknown, _to: unknown, limit: number) => ({
        data:
          limit === 500
            ? []
            : served.rows.filter(({ mills }) => !from || mills >= Date.parse(String(from))),
      }));

      served.rows = [older];
      store.handleDelete(bulkDelete());
      await vi.advanceTimersByTimeAsync(2_000);

      expect(store.entries.map((entry) => entry._id)).toEqual(["older"]);
      expect(toast.success).not.toHaveBeenCalled();
      store.destroy();
    });

    it("reads again for one that comes after the first was read", async () => {
      const { served, store } = await startHolding();
      store.handleDelete(bulkDelete());
      await vi.advanceTimersByTimeAsync(2_000);

      served.rows = [kept];
      store.handleDelete(bulkDelete());
      await vi.advanceTimersByTimeAsync(2_000);

      expect(store.entries.map((entry) => entry._id)).toEqual(["kept"]);
      store.destroy();
    });

    it("takes a reading that still waited in a running burst of creates", async () => {
      const { served, store } = await startHolding();
      const wrong = { _id: "late", type: "sgv", sgv: 310, mills: NOW - MINUTE };
      store.handleCreate({ colName: "entries", doc: wrong });
      served.rows = [kept];
      store.handleDelete(bulkDelete());

      // Each create puts off the flush of the batch, past the start of the read.
      for (let sent = 0; sent < 30; sent++) {
        await vi.advanceTimersByTimeAsync(50);
        store.handleCreate({ colName: "entries", doc: { ...kept, _id: "kept", ...sgvOf(kept) } });
      }
      await vi.advanceTimersByTimeAsync(1_000);

      expect(store.entries.map((entry) => entry._id)).toEqual(["kept"]);
      store.destroy();
    });

    it("starts no read for another collection, or once the store has stopped", async () => {
      const { store } = await startHolding();
      const reads = glucoseReads();

      store.handleDelete(bulkDelete("food"));
      await vi.advanceTimersByTimeAsync(10_000);
      store.handleDelete(bulkDelete());
      store.destroy();
      await vi.advanceTimersByTimeAsync(10_000);

      expect(glucoseReads()).toBe(reads);
    });
  });

  it("lands the other lists when one answer cannot be merged", async () => {
    const store = await start();
    let careReads = 0;
    api.emptyPage.mockImplementation(async (_from: unknown, _to: unknown, limit: number) => ({
      data: limit !== 500 ? [] : careReads++ === 0 ? [null] : [{ id: "c1", mills: NOW }],
    }));

    await store.performBackfillIfNeeded(true);

    expect(store.readFailed("boluses")).toBe(true);
    expect(
      store.readFailed("carbIntakes", "bgChecks", "notes", "deviceEvents", "basalInjections")
    ).toBe(false);
    expect(store.deviceEvents).toEqual([{ id: "c1", mills: NOW }]);
    store.destroy();
  });

  it("bumps the treatment revision only when it changes a record", async () => {
    let insulin = 1;
    api.emptyPage.mockImplementation(async (_from: unknown, _to: unknown, limit: number) => ({
      data: limit === 500 ? [{ id: "b1", insulin, mills: NOW }] : [],
    }));
    const store = await start();
    const before = store.treatmentRevision;

    await store.performBackfillIfNeeded(true);
    expect(store.treatmentRevision).toBe(before);
    insulin = 2;
    await store.performBackfillIfNeeded(true);

    expect(store.boluses[0].insulin).toBe(2);
    expect(store.treatmentRevision).toBe(before + 1);
    store.destroy();
  });

  it("runs once more for all that ask while a backfill is in flight", async () => {
    const store = await start();
    let answer!: (state: null) => void;
    api.getCurrentTherapyState.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));

    const first = store.performBackfillIfNeeded(true);
    const second = store.performBackfillIfNeeded(true);
    const third = store.performBackfillIfNeeded(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(backfills()).toBe(1);
    answer(null);
    await Promise.all([first, second, third]);

    expect(backfills()).toBe(2);
    store.destroy();
  });

  it("ends a queued backfill when the store stops before it starts", async () => {
    const store = await start();
    const running = store.performBackfillIfNeeded(true);
    const queued = store.performBackfillIfNeeded(true);
    store.destroy();

    await Promise.all([running, queued]);

    expect(backfills()).toBe(1);
  });

  describe("with a gap in a list", () => {
    it("tries again after 30 seconds, and stops once the list has none", async () => {
      const store = await start();
      failNextBolusRead();
      await store.performBackfillIfNeeded(true);

      await vi.advanceTimersByTimeAsync(29_000);
      expect(backfills()).toBe(1);
      expect(store.readFailed("boluses")).toBe(true);
      await vi.advanceTimersByTimeAsync(1_000);
      expect(backfills()).toBe(2);
      expect(store.readFailed("boluses")).toBe(false);
      await vi.advanceTimersByTimeAsync(4 * MINUTE);

      expect(backfills()).toBe(2);
      store.destroy();
    });

    it("does not ask a refused list again with the one that failed", async () => {
      const store = await start();
      let careReads = 0;
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) => {
        if (limit !== 500) return Promise.resolve({ data: [] });
        const nth = careReads++;
        if (nth === 0) return Promise.reject(new Error("offline"));
        if (nth === 1) return Promise.reject(new ApiException("Refused", 403, "", {}, null));
        return Promise.resolve({ data: [] });
      });
      await store.performBackfillIfNeeded(true);

      await vi.advanceTimersByTimeAsync(30_000);

      expect(careReads).toBe(CARE_LISTS.length * 2 - 1);
      expect([store.readFailed("boluses"), store.readFailed("carbIntakes")]).toEqual([false, true]);
      store.destroy();
    });

    it("does not announce a recovered first load as missed data", async () => {
      api.emptyPage.mockRejectedValue(new Error("offline"));
      const store = await start();
      api.emptyPage.mockResolvedValue({ data: [{ id: "a", mgdl: 100, mills: NOW }] });

      await vi.advanceTimersByTimeAsync(30_000);

      expect(store.boluses).toHaveLength(1);
      expect(toast.success).not.toHaveBeenCalled();
      store.destroy();
    });

    it("tries again after a first read that failed", async () => {
      api.emptyPage.mockRejectedValue(new Error("offline"));
      const store = await start();
      expect(store.readFailed("boluses")).toBe(true);
      api.emptyPage.mockResolvedValue({ data: [] });

      await vi.advanceTimersByTimeAsync(30_000);

      expect(store.readFailed("boluses", "glucose")).toBe(false);
      store.destroy();
    });

    it("waits twice as long after each failure, up to five minutes", async () => {
      const store = await start();
      api.emptyPage.mockRejectedValue(new Error("offline"));
      await store.performBackfillIfNeeded(true);

      const waits: number[] = [];
      let waited = 0;
      while (waits.length < 6) {
        const before = backfills();
        await vi.advanceTimersByTimeAsync(10_000);
        waited += 10;
        if (backfills() > before) {
          waits.push(waited);
          waited = 0;
        }
      }

      expect(waits).toEqual([30, 60, 120, 240, 300, 300]);
      store.destroy();
    });

    it("does not try while the page is hidden", async () => {
      const store = await start();
      failNextBolusRead();
      await store.performBackfillIfNeeded(true);
      vi.stubGlobal("document", { visibilityState: "hidden", removeEventListener: vi.fn() });

      await vi.advanceTimersByTimeAsync(10 * MINUTE);

      expect(backfills()).toBe(1);
      store.destroy();
    });

    it("does not try after the store stopped", async () => {
      const store = await start();
      failNextBolusRead();
      const backfill = store.performBackfillIfNeeded(true);
      store.destroy();
      await backfill;

      await vi.advanceTimersByTimeAsync(10 * MINUTE);

      expect(backfills()).toBe(1);
    });
  });
});

describe("RealtimeStore starting reads", () => {
  const reading = { id: "sg-1", mills: 1_000, mgdl: 120 };
  const record = { id: "rec-1", mills: 1_000 };
  const thresholds = { low: 70, high: 180 };

  /** A store with a socket URL, so `initialize()` runs the starting reads, and a stubbed connect. */
  function connectingStore(): {
    store: TestStore;
    connect: ReturnType<typeof vi.fn>;
    prefetchTicket: ReturnType<typeof vi.fn>;
  } {
    const store = makeStore("http://localhost");
    const connect = vi.fn();
    const prefetchTicket = vi.fn();
    store.websocketClient.connect = connect;
    store.websocketClient.prefetchTicket = prefetchTicket;
    return { store, connect, prefetchTicket };
  }

  function deferred<T>(): {
    promise: Promise<T>;
    resolve(value: T): void;
    reject(error: unknown): void;
  } {
    let resolve!: (value: T) => void;
    let reject!: (error: unknown) => void;
    const promise = new Promise<T>((res, rej) => {
      resolve = res;
      reject = rej;
    });
    return { promise, resolve, reject };
  }

  /** Runs pending microtasks without firing any timer. */
  async function drainMicrotasks(): Promise<void> {
    for (let i = 0; i < 50; i++) await Promise.resolve();
  }

  beforeEach(() => {
    vi.useFakeTimers();
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42, thresholds });
    api.emptyList.mockResolvedValue([]);
    // The glucose read asks for up to 1000 readings; the day's other record reads for 500.
    api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
      Promise.resolve({ data: limit === 1000 ? [reading] : limit === 500 ? [record] : [] })
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.clearAllMocks();
    api.emptyPage.mockReset();
  });

  it("requests the socket ticket while the reads are in flight", async () => {
    const therapy = deferred<null>();
    api.getCurrentTherapyState.mockReturnValue(therapy.promise);
    const { store, prefetchTicket } = connectingStore();
    let readSettled = false;
    therapy.promise.then(() => (readSettled = true));

    const initialized = store.initialize();

    expect(prefetchTicket).toHaveBeenCalledTimes(1);
    expect(readSettled).toBe(false);

    therapy.resolve(null);
    await vi.advanceTimersByTimeAsync(0);
    await initialized;
    store.destroy();
  });

  it("starts without therapy state when its read fails, and says so", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    api.getCurrentTherapyState.mockRejectedValue(new Error("down"));
    const { store } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.chartThresholds).toBeNull();
    expect(store.readFailed("therapyState")).toBe(true);
    expect(error).toHaveBeenCalledWith("Failed to load current therapy state:", expect.any(Error));
    error.mockRestore();
    store.destroy();
  });

  it("does not request a socket ticket without a socket URL", async () => {
    const store = makeStore();
    const prefetchTicket = vi.fn();
    store.websocketClient.prefetchTicket = prefetchTicket;

    await store.initialize();

    expect(prefetchTicket).not.toHaveBeenCalled();
    store.destroy();
  });

  it("applies the current reading while the other reads are still pending", async () => {
    const definitions = deferred<unknown[]>();
    api.getTrackerDefinitions.mockReturnValueOnce(definitions.promise);
    const { store, connect } = connectingStore();

    void store.initialize();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.currentReadingLoaded).toBe(true);
    expect(store.currentEntry?.sgv).toBe(120);
    expect(store.currentReservoir).toBe(42);
    expect(store.chartThresholds).toEqual(thresholds);
    expect(store.isReady).toBe(false);
    expect(store.boluses).toEqual([]);
    expect(connect).not.toHaveBeenCalled();

    definitions.resolve([]);
    await vi.advanceTimersByTimeAsync(0);
    store.destroy();
  });

  it("applies the other reads in a later task, then marks the store ready and connects", async () => {
    const definitions = deferred<unknown[]>();
    api.getTrackerDefinitions.mockReturnValueOnce(definitions.promise);
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    definitions.resolve([]);
    await drainMicrotasks();

    expect(store.boluses).toEqual([]);
    expect(store.isReady).toBe(false);
    expect(connect).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.boluses).toEqual([record]);
    expect(store.isReady).toBe(true);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  it("waits for each list's first read until it lands, and for none where the store never starts", async () => {
    const definitions = deferred<unknown[]>();
    api.getTrackerDefinitions.mockReturnValueOnce(definitions.promise);
    const { store } = connectingStore();
    const early = ["glucose", "therapyState"] as const;
    const late = [
      "boluses",
      "carbIntakes",
      "bgChecks",
      "notes",
      "deviceEvents",
      "basalInjections",
      "trackers",
      "notifications",
    ] as const;
    const awaited = () => [...early, ...late].filter((list) => store.awaitsFirstRead(list));

    expect(awaited()).toEqual([]);
    store.readsLiveData = () => true;
    expect(awaited()).toEqual([...early, ...late]);

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    expect(awaited()).toEqual(late);
    expect(store.awaitsFirstRead("glucose", "boluses")).toBe(true);

    definitions.resolve([]);
    await vi.advanceTimersByTimeAsync(0);
    await initialized;
    expect(awaited()).toEqual([]);
    store.destroy();
  });

  it("applies the current reading in an earlier task than the rest when everything lands at once", async () => {
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await drainMicrotasks();

    expect(store.currentReadingLoaded).toBe(true);
    expect(store.isReady).toBe(false);
    expect(store.boluses).toEqual([]);

    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.isReady).toBe(true);
    expect(store.boluses).toEqual([record]);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  /** A document in the given visibility, with `requestAnimationFrame` held until `frame()` runs it. */
  function onDocument(visibilityState: "visible" | "hidden"): { frame(): void } {
    const frames: FrameRequestCallback[] = [];
    vi.stubGlobal("document", {
      visibilityState,
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    });
    vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) =>
      frames.push(callback)
    );
    vi.stubGlobal("cancelAnimationFrame", vi.fn());
    return { frame: () => frames.splice(0).forEach((callback) => callback(0)) };
  }

  it("waits for a frame before applying the other reads in a visible document", async () => {
    const { frame } = onDocument("visible");
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.currentReadingLoaded).toBe(true);
    expect(store.isReady).toBe(false);
    expect(connect).not.toHaveBeenCalled();

    frame();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.isReady).toBe(true);
    expect(store.boluses).toEqual([record]);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  it("does not wait for a frame in a hidden document", async () => {
    onDocument("hidden");
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.isReady).toBe(true);
    expect(connect).toHaveBeenCalledTimes(1);
    await initialized;
    store.destroy();
  });

  it("is ready once the other reads settle even when one of them fails", async () => {
    api.emptyList.mockRejectedValue(new Error("offline"));
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.isReady).toBe(true);
    expect(store.currentReadingLoaded).toBe(true);
    expect(store.boluses).toEqual([record]);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  describe("what a list's first read answered", () => {
    const quiet = () => vi.spyOn(console, "error").mockImplementation(() => {});
    const offline = () => new Error("offline");
    const refusal = (status: number) => new ApiException("Refused", status, "", {}, null);
    const failedLists = (store: TestStore) => READ_LISTS.filter((list) => store.readFailed(list));
    /** The day-record lists in the order the first load reads them. */
    const RECORD_LISTS = [
      "boluses",
      "carbIntakes",
      "bgChecks",
      "notes",
      "deviceEvents",
      "basalInjections",
    ] as const;

    async function start(): Promise<TestStore> {
      const { store } = connectingStore();
      const initialized = store.initialize();
      await vi.advanceTimersByTimeAsync(0);
      await initialized;
      return store;
    }

    /** Rejects the nth day-record read of the first load with `error`. */
    function failRecordRead(nth: number, error: unknown = offline()): void {
      let recordReads = 0;
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) => {
        if (limit === 1000) return Promise.resolve({ data: [reading] });
        return recordReads++ === nth ? Promise.reject(error) : Promise.resolve({ data: [] });
      });
    }

    /** Fails the first load of every day-record list. */
    function failRowReads(): void {
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        limit === 1000 || limit === RECENT_READINGS
          ? Promise.resolve({ data: [reading] })
          : Promise.reject(offline())
      );
    }

    /** A store on a page whose return to view the test drives. */
    async function startOnPage(): Promise<{ store: TestStore; show(): Promise<void> }> {
      vi.stubGlobal("document", {
        visibilityState: "visible",
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      });
      vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
      const store = await start();
      store.websocketClient.ensureConnected = vi.fn();
      return {
        store,
        show: async () => {
          store.handleVisibilityChange?.();
          await vi.advanceTimersByTimeAsync(0);
        },
      };
    }

    const pushed = (id: string) =>
      ({ id, shownInBell: true, raisedOnDevice: false }) as InAppNotificationDto;

    it("reads every list as loaded when each read answers, empty or not", async () => {
      const store = await start();

      expect(failedLists(store)).toEqual([]);
      store.destroy();
    });

    it.each(RECORD_LISTS.map((list, nth) => [list, nth] as const))(
      "reads only %s as failed when its read failed",
      async (list, nth) => {
        const error = quiet();
        failRecordRead(nth);
        const store = await start();

        expect(failedLists(store)).toEqual([list]);
        expect(store.readFailed("notifications", list)).toBe(true);
        expect(store[list]).toEqual([]);
        expect(store.isReady).toBe(true);
        expect(error).toHaveBeenCalledWith(`Failed to load ${list}:`, expect.any(Error));
        error.mockRestore();
        store.destroy();
      }
    );

    it.each([
      ["notifications", "notifications", () => api.emptyList.mockRejectedValue(offline())],
      [
        "trackers",
        "active trackers",
        () => api.getActiveTrackerInstances.mockRejectedValueOnce(offline()),
      ],
      [
        "trackers",
        "tracker definitions",
        () => api.getTrackerDefinitions.mockRejectedValueOnce(offline()),
      ],
    ])("reads %s as failed when its read of %s failed", async (list, read, fail) => {
      const error = quiet();
      fail();
      const store = await start();

      expect(failedLists(store)).toEqual([list]);
      expect(error).toHaveBeenCalledWith(`Failed to load ${read}:`, expect.any(Error));
      error.mockRestore();
      store.destroy();
    });

    it("holds each list's first read in that list", async () => {
      const store = await start();

      for (const list of RECORD_LISTS) expect(store[list]).toEqual([record]);
      store.destroy();
    });

    it("reads a page without rows as an empty list, on the first read and in a backfill", async () => {
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve(limit === 1000 ? { data: [reading] } : {})
      );
      const store = await start();
      expect(failedLists(store)).toEqual([]);

      await store.performBackfillIfNeeded(true);

      for (const list of RECORD_LISTS) expect(store[list]).toEqual([]);
      store.destroy();
    });

    it.each([
      ["boluses", 401, () => failRecordRead(0, refusal(401)), (s: TestStore) => s.boluses],
      [
        "deviceEvents",
        403,
        () => failRecordRead(4, refusal(403)),
        (s: TestStore) => s.deviceEvents,
      ],
      [
        "notifications",
        401,
        () => api.emptyList.mockRejectedValue(refusal(401)),
        (s: TestStore) => s.inAppNotifications,
      ],
      [
        "active trackers",
        403,
        () => api.getActiveTrackerInstances.mockRejectedValueOnce(refusal(403)),
        (s: TestStore) => s.trackerInstances,
      ],
      [
        "tracker definitions",
        401,
        () => api.getTrackerDefinitions.mockRejectedValueOnce(refusal(401)),
        (s: TestStore) => s.trackerDefinitions,
      ],
    ])(
      "reads %s as loaded and empty when its read was refused (%i)",
      async (_list, _status, refuse, held) => {
        const error = quiet();
        refuse();
        const store = await start();

        expect(failedLists(store)).toEqual([]);
        expect(held(store)).toEqual([]);
        expect(error).not.toHaveBeenCalled();
        error.mockRestore();
        store.destroy();
      }
    );

    it.each([
      ["refused the read", () => failRecordRead(0, refusal(403))],
      [
        "withheld the records",
        () =>
          api.emptyPage
            .mockResolvedValueOnce({ data: [reading] })
            .mockResolvedValueOnce({ data: [], withheld: true }),
      ],
    ])("tells a list from an empty one when the server %s", async (_name, refuse) => {
      const error = quiet();
      refuse();
      const store = await start();
      store.readsLiveData = () => true;

      const refused = READ_LISTS.filter(
        (list) => list !== "notifications" && list !== "therapyState" && store.readRefused(list)
      );
      expect(refused).toEqual(["boluses"]);
      expect(failedLists(store)).toEqual([]);
      error.mockRestore();
      store.destroy();
    });

    it("tells glucose from none for a reader it does not run for", () => {
      const store = makeStore();
      store.readsLiveData = () => false;
      expect(store.readRefused("glucose")).toBe(true);
      expect(store.readRefused("boluses")).toBe(false);
      store.readsLiveData = () => true;
      expect(store.readRefused("glucose")).toBe(false);
      store.destroy();
    });

    it.each([
      ["says so", () => api.getLegacyFallbacks.mockResolvedValue({ trackersWithheld: true })],
      ["refuses the read", () => api.getLegacyFallbacks.mockRejectedValue(refusal(401))],
    ])("tells trackers the reader may not see from none when the server %s", async (_n, answer) => {
      const error = quiet();
      answer();
      const store = await start();
      expect(store.readRefused("trackers")).toBe(true);
      expect(error).not.toHaveBeenCalled();

      api.getLegacyFallbacks.mockResolvedValue(read([]));
      await store.refreshTrackers();

      expect(store.readRefused("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("does not say there are no trackers until the server says the reader may see them", async () => {
      const error = quiet();
      let answer!: (value: LegacyFallbacksDto) => void;
      api.getLegacyFallbacks.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
      const store = await start();
      store.readsLiveData = () => true;
      expect(store.awaitsFirstRead("trackers")).toBe(true);
      expect(store.awaitsFirstRead("notifications")).toBe(false);

      answer(read([]));
      await vi.advanceTimersByTimeAsync(0);

      expect(store.awaitsFirstRead("trackers")).toBe(false);
      expect(store.readFailed("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("counts trackers as failed while whether the reader may see them is not known", async () => {
      const error = quiet();
      api.getTrackerDefinitions.mockResolvedValue([]);
      api.getLegacyFallbacks.mockRejectedValueOnce(offline());
      const store = await start();
      store.readsLiveData = () => true;
      expect(store.awaitsFirstRead("trackers")).toBe(false);
      expect(store.readFailed("trackers")).toBe(true);

      api.getLegacyFallbacks.mockResolvedValue(read([]));
      await store.refreshTrackers();

      expect(store.readFailed("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("clears a failed trackers read when a refresh succeeds", async () => {
      const error = quiet();
      api.getActiveTrackerInstances.mockRejectedValueOnce(offline());
      const store = await start();
      expect(store.readFailed("trackers")).toBe(true);

      await store.refreshTrackers();

      expect(store.readFailed("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("clears a failed trackers read, and logs nothing, when a refresh is refused", async () => {
      const error = quiet();
      api.getActiveTrackerInstances.mockRejectedValueOnce(offline());
      const store = await start();
      error.mockClear();
      api.getActiveTrackerInstances.mockRejectedValueOnce(refusal(403));

      await store.refreshTrackers();

      expect(store.readFailed("trackers")).toBe(false);
      expect(store.trackerDefinitions).toEqual([]);
      expect(store.trackerInstances).toEqual([]);
      expect(error).not.toHaveBeenCalled();
      error.mockRestore();
      store.destroy();
    });

    it("keeps a failed trackers read through a refresh that fails again", async () => {
      const error = quiet();
      api.getActiveTrackerInstances
        .mockRejectedValueOnce(offline())
        .mockRejectedValueOnce(offline());
      const store = await start();

      await store.refreshTrackers();

      expect(store.readFailed("trackers")).toBe(true);
      expect(error).toHaveBeenCalledWith("Failed to load trackers:", expect.any(Error));
      error.mockRestore();
      store.destroy();
    });

    it("keeps the trackers a refresh loaded when the first read fails after it", async () => {
      const error = quiet();
      const firstRead = deferred<unknown[]>();
      api.getActiveTrackerInstances.mockReturnValueOnce(firstRead.promise);
      const { store } = connectingStore();
      const initialized = store.initialize();

      await store.refreshTrackers();
      expect(store.readFailed("trackers")).toBe(false);
      firstRead.reject(offline());
      await vi.advanceTimersByTimeAsync(0);
      await initialized;

      expect(store.readFailed("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("clears each failed record list when a backfill brings it rows", async () => {
      const error = quiet();
      failRowReads();
      const store = await start();
      expect([...failedLists(store)].sort()).toEqual([...RECORD_LISTS].sort());
      api.emptyPage.mockResolvedValue({ data: [record] });

      await store.performBackfillIfNeeded(true);

      expect(failedLists(store)).toEqual([]);
      expect(store.boluses).toEqual([record]);
      error.mockRestore();
      store.destroy();
    });

    it("clears each failed record list when a backfill answers with no rows", async () => {
      const error = quiet();
      failRowReads();
      const store = await start();
      api.emptyPage.mockResolvedValue({ data: [] });

      await store.performBackfillIfNeeded(true);

      expect(failedLists(store)).toEqual([]);
      error.mockRestore();
      store.destroy();
    });

    describe("a backfill that fails", () => {
      /**
       * The emptyPage reads of one backfill, in the order it starts them: glucose, then the
       * records.
       */
      const BACKFILL_ORDER = ["glucose", ...RECORD_LISTS] as const;

      /** Fails the backfill's read of one list and answers the rest with `rows`. */
      function failBackfillRead(list: (typeof BACKFILL_ORDER)[number], rows = []) {
        let read = 0;
        api.emptyPage.mockImplementation(() =>
          BACKFILL_ORDER[read++] === list
            ? Promise.reject(offline())
            : Promise.resolve({ data: rows })
        );
      }

      it.each(BACKFILL_ORDER)(
        "reads only %s as failed and keeps the rows it holds",
        async (list) => {
          const error = quiet();
          const store = await start();
          const held = list === "glucose" ? store.entries : store[list];
          expect(held.length).toBeGreaterThan(0);
          failBackfillRead(list);

          await store.performBackfillIfNeeded(true);

          expect(failedLists(store)).toEqual([list]);
          expect(list === "glucose" ? store.entries : store[list]).toEqual(held);
          expect(error).toHaveBeenCalledWith(`Failed to load ${list} backfill:`, expect.any(Error));
          error.mockRestore();
          store.destroy();
        }
      );

      it("counts the lists that answered, and not the one that failed", async () => {
        const error = quiet();
        const store = await start();
        const missed = { id: "rec-2", mills: 2_000 };
        let read = 0;
        api.emptyPage.mockImplementation(() =>
          BACKFILL_ORDER[read++] === "boluses"
            ? Promise.reject(offline())
            : Promise.resolve({ data: read === 3 ? [missed] : [] })
        );

        await store.performBackfillIfNeeded(true);

        expect(store.carbIntakes).toContainEqual(missed);
        expect(error).toHaveBeenCalledWith("Failed to load boluses backfill:", expect.any(Error));
        expect(toast.success).toHaveBeenCalledWith("Synced 1 missed data points");
        error.mockRestore();
        store.destroy();
      });

      it.each([401, 403])(
        "marks the lists a %i refusal ends, logs nothing and does not ask them again by itself",
        async (status) => {
          const error = quiet();
          const store = await start();
          api.emptyPage.mockRejectedValue(refusal(status));

          await store.performBackfillIfNeeded(true);

          expect([...failedLists(store)].sort()).toEqual(["glucose", ...RECORD_LISTS].sort());
          expect(error).not.toHaveBeenCalled();
          expect(toast.success).not.toHaveBeenCalled();
          api.emptyPage.mockClear();
          await vi.advanceTimersByTimeAsync(10 * 60_000);
          expect(api.emptyPage).not.toHaveBeenCalled();
          error.mockRestore();
          store.destroy();
        }
      );

      it("clears the failed mark when a later backfill brings rows", async () => {
        const error = quiet();
        const store = await start();
        failBackfillRead("notes");
        await store.performBackfillIfNeeded(true);
        expect(store.readFailed("notes")).toBe(true);
        api.emptyPage.mockResolvedValue({ data: [record] });

        await store.performBackfillIfNeeded(true);

        expect(failedLists(store)).toEqual([]);
        expect(store.notes).toEqual([record]);
        error.mockRestore();
        store.destroy();
      });

      it("reads the failed list again when the page returns to view", async () => {
        const error = quiet();
        const { store, show } = await startOnPage();
        failBackfillRead("boluses");
        await store.performBackfillIfNeeded(true);
        expect(store.readFailed("boluses")).toBe(true);
        api.emptyPage.mockClear();
        const isOneDayRead = (from: unknown) =>
          Date.now() - Date.parse(String(from)) > 12 * 3_600_000;
        api.emptyPage.mockImplementation((from: unknown) =>
          Promise.resolve({ data: isOneDayRead(from) ? [record] : [] })
        );

        await show();

        // The boluses are the first of the care lists to read.
        expect(isOneDayRead(api.emptyPage.mock.calls[0]?.[0])).toBe(true);
        expect(store.readFailed("boluses")).toBe(false);
        error.mockRestore();
        store.destroy();
      });
    });

    it.each([
      ["bolus", "boluses"],
      ["carbIntake", "carbIntakes"],
      ["bgCheck", "bgChecks"],
      ["note", "notes"],
      ["deviceEvent", "deviceEvents"],
      ["basalInjection", "basalInjections"],
    ] as const)(
      "shows a %s event in a failed list, which stays failed",
      async (recordType, list) => {
        const error = quiet();
        failRowReads();
        const store = await start();

        store.handleCreate({ recordType, doc: { id: "r-1", mills: Date.now() } } as StorageEvent);

        expect(store[list]).toEqual([expect.objectContaining({ id: "r-1" })]);
        expect([...failedLists(store)].sort()).toEqual([...RECORD_LISTS].sort());
        error.mockRestore();
        store.destroy();
      }
    );

    it.each([
      [
        "a delete",
        (store: TestStore) =>
          store.handleDelete({ recordType: "bolus", id: "b-1" } as StorageEvent),
      ],
      [
        "a record from before the day the store holds",
        (store: TestStore) =>
          store.handleCreate({
            recordType: "bolus",
            doc: { id: "b-1", mills: Date.now() - 2 * 24 * 60 * 60 * 1000 },
          } as StorageEvent),
      ],
    ])("keeps a failed list failed after %s, which leaves it empty", async (_event, send) => {
      const error = quiet();
      failRecordRead(0);
      const store = await start();

      send(store);

      expect(store.readFailed("boluses")).toBe(true);
      error.mockRestore();
      store.destroy();
    });

    describe("a list whose backfill failed", () => {
      const held = { id: "b-1", mills: Date.now() };
      async function startBackfillFailed(): Promise<TestStore> {
        const store = await start();
        store.handleCreate({ recordType: "bolus", doc: held } as StorageEvent);
        api.emptyPage.mockRejectedValue(offline());
        await store.performBackfillIfNeeded(true);
        expect(store.readFailed("boluses")).toBe(true);
        expect(store.boluses).toContainEqual(held);
        return store;
      }

      it.each([
        [
          "a delete",
          (store: TestStore) =>
            store.handleDelete({ recordType: "bolus", id: "other" } as StorageEvent),
        ],
        [
          "a delete of a row it holds",
          (store: TestStore) =>
            store.handleDelete({ recordType: "bolus", id: "b-1" } as StorageEvent),
        ],
        [
          "an update of a row it holds",
          (store: TestStore) =>
            store.handleUpdate({
              recordType: "bolus",
              doc: { ...held, mills: held.mills + 1 },
            } as StorageEvent),
        ],
      ])("stays failed through %s", async (_event, send) => {
        const error = quiet();
        const store = await startBackfillFailed();

        send(store);

        expect(store.readFailed("boluses")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("shows a row an event brings, and stays failed", async () => {
        const error = quiet();
        const store = await startBackfillFailed();

        store.handleCreate({
          recordType: "bolus",
          doc: { id: "b-2", mills: Date.now() },
        } as StorageEvent);

        expect(store.boluses.map((bolus) => bolus.id)).toContain("b-2");
        expect(store.readFailed("boluses")).toBe(true);
        error.mockRestore();
        store.destroy();
      });
    });

    describe("a live event, for the readings and a record list alike", () => {
      async function startFailedHoldingOneEach(): Promise<TestStore> {
        const store = await start();
        store.handleCreate({
          recordType: "bolus",
          doc: { id: "b-1", mills: Date.now() },
        } as StorageEvent);
        setListRead(store as unknown as RealtimeStore, "glucose", "failed");
        setListRead(store as unknown as RealtimeStore, "boluses", "failed");
        return store;
      }

      const stillFailed = (store: TestStore) => [
        store.readFailed("glucose"),
        store.readFailed("boluses"),
      ];

      it("keeps both failed when it brings only a row each holds", async () => {
        const store = await startFailedHoldingOneEach();

        store.handleDataUpdate({ data: [store.entries[0]] });
        store.handleCreate({ recordType: "bolus", doc: store.boluses[0] } as StorageEvent);

        expect(stillFailed(store)).toEqual([true, true]);
        store.destroy();
      });

      it("shows a row each lacked, and keeps both failed", async () => {
        const store = await startFailedHoldingOneEach();

        store.handleDataUpdate({
          data: [{ _id: "live-2", type: "sgv", sgv: 151, mills: Date.now() }],
        });
        store.handleCreate({
          recordType: "bolus",
          doc: { id: "b-2", mills: Date.now() },
        } as StorageEvent);

        expect(store.entries[0]._id).toBe("live-2");
        expect(store.boluses.map((bolus) => bolus.id)).toContain("b-2");
        expect(stillFailed(store)).toEqual([true, true]);
        store.destroy();
      });
    });

    it("keeps a failed notifications list failed when a pushed notification's read fails", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValue(offline());
      const store = await start();

      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
      await vi.advanceTimersByTimeAsync(0);

      expect(store.readFailed("notifications")).toBe(true);
      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-1"]);
      error.mockRestore();
      store.destroy();
    });

    it("holds the full list a pushed notification reads when the first read failed", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValueOnce(offline());
      const store = await start();
      const actions = [{ actionId: "ack", label: "mute_for_me" }];
      api.emptyList.mockResolvedValue([{ ...pushed("n-1"), actions }, pushed("n-2")]);

      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
      await vi.advanceTimersByTimeAsync(0);

      expect(store.readFailed("notifications")).toBe(false);
      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-1", "n-2"]);
      expect(store.inAppNotifications[0].actions).toEqual(actions);
      error.mockRestore();
      store.destroy();
    });

    it("holds from that list no notification this session is dismissing or archived", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValueOnce(offline());
      const store = await start();
      const served = deferred<InAppNotificationDto[]>();
      api.emptyList.mockReturnValueOnce(served.promise);

      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
      store.websocketClient.eventHandlers.notificationArchived?.(pushed("n-3"));
      store.removeNotification("n-1");
      served.resolve([pushed("n-1"), pushed("n-2"), pushed("n-3")]);
      await vi.advanceTimersByTimeAsync(0);

      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-2"]);
      error.mockRestore();
      store.destroy();
    });

    it("re-reads the failed lists when the page becomes visible again", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValueOnce(offline());
      failRecordRead(0);
      const { store, show } = await startOnPage();
      expect(failedLists(store)).toEqual(["notifications", "boluses"]);
      api.emptyList.mockResolvedValue([pushed("n-1")]);
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 500 ? [record] : [] })
      );

      await show();

      expect(failedLists(store)).toEqual([]);
      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-1"]);
      expect(store.boluses).toEqual([record]);
      error.mockRestore();
      store.destroy();
    });

    it("keeps a push and a mark-read that came while the re-read was out", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValueOnce(offline());
      const { store, show } = await startOnPage();
      const reread = deferred<InAppNotificationDto[]>();
      api.emptyList
        .mockReturnValueOnce(reread.promise)
        .mockResolvedValue([pushed("n-0"), pushed("n-1")]);

      await show();
      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
      store.markNotificationsRead((n) => n.id === "n-1");
      reread.resolve([pushed("n-0")]);
      await vi.advanceTimersByTimeAsync(0);
      expect(store.readFailed("notifications")).toBe(false);

      expect(store.inAppNotifications.map((n) => [n.id, Boolean(n.readAt)])).toEqual([
        ["n-0", false],
        ["n-1", true],
      ]);
      error.mockRestore();
      store.destroy();
    });

    it("keeps the notifications it shows when a later read is refused", async () => {
      api.emptyList.mockResolvedValueOnce([pushed("n-1")]);
      const { store, show } = await startOnPage();
      api.emptyList.mockRejectedValue(refusal(401));

      await show();

      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-1"]);
      expect(store.readFailed("notifications")).toBe(false);
      store.destroy();
    });

    it("keeps a list failed when its re-read fails again", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValue(offline());
      const { store, show } = await startOnPage();

      await show();

      expect(store.readFailed("notifications")).toBe(true);
      error.mockRestore();
      store.destroy();
    });

    it("re-reads failed trackers through the tracker refresh", async () => {
      const error = quiet();
      api.getActiveTrackerInstances.mockRejectedValueOnce(offline());
      const { store, show } = await startOnPage();

      await show();

      expect(store.readFailed("trackers")).toBe(false);
      error.mockRestore();
      store.destroy();
    });

    it("merges a re-read with what a live update brought while it was in flight", async () => {
      const error = quiet();
      failRecordRead(0);
      const { store, show } = await startOnPage();
      const reread = deferred<{ data: unknown[] }>();
      const live = { id: "rec-2", mills: Date.now() };
      let recordReads = 0;
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        limit === 500 && recordReads++ === 0 ? reread.promise : Promise.resolve({ data: [] })
      );

      await show();
      store.handleCreate({ recordType: "bolus", doc: live } as StorageEvent);
      reread.resolve({ data: [record, live] });
      await vi.advanceTimersByTimeAsync(0);

      expect(store.boluses.map((bolus) => bolus.id)).toEqual(["rec-2", "rec-1"]);
      error.mockRestore();
      store.destroy();
    });

    describe("the glucose readings", () => {
      const glucoseRead = (outcome: () => Promise<unknown>) =>
        api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
          limit === 1000 ? outcome() : Promise.resolve({ data: [] })
        );
      const liveReading = { _id: "live-1", type: "sgv", sgv: 150, mills: Date.now() };

      it("reads only the glucose as failed when its read failed", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();

        expect(failedLists(store)).toEqual(["glucose"]);
        expect(store.entries).toEqual([]);
        expect(store.currentReadingLoaded).toBe(true);
        expect(error).toHaveBeenCalledWith("Failed to load glucose:", expect.any(Error));
        error.mockRestore();
        store.destroy();
      });

      it("reads a failed top-up of a sparse window as a failed read", async () => {
        const error = quiet();
        api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
          limit === 1000
            ? Promise.resolve({ data: [] })
            : limit === RECENT_READINGS
              ? Promise.reject(offline())
              : Promise.resolve({ data: [] })
        );
        const store = await start();

        expect(store.readFailed("glucose")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("reads a window with no readings as loaded", async () => {
        glucoseRead(() => Promise.resolve({ data: [] }));
        const store = await start();

        expect(failedLists(store)).toEqual([]);
        expect(store.entries).toEqual([]);
        store.destroy();
      });

      it.each([401, 403])("reads a %s refusal as loaded and empty", async (status) => {
        const error = quiet();
        glucoseRead(() => Promise.reject(refusal(status)));
        const store = await start();

        expect(failedLists(store)).toEqual([]);
        expect(store.entries).toEqual([]);
        expect(error).not.toHaveBeenCalled();
        error.mockRestore();
        store.destroy();
      });

      it("reads again when the page returns to view, and holds the readings", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const { store, show } = await startOnPage();
        expect(store.readFailed("glucose")).toBe(true);
        api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
          Promise.resolve({ data: limit === 1000 ? [reading] : [] })
        );

        await show();

        expect(store.readFailed("glucose")).toBe(false);
        expect(store.entries.map((entry) => entry.sgv)).toEqual([120]);
        error.mockRestore();
        store.destroy();
      });

      it("does not read again a read that answered", async () => {
        const { store, show } = await startOnPage();
        api.emptyPage.mockClear();
        api.emptyPage.mockRejectedValue(offline());

        await show();

        const glucoseReads = api.emptyPage.mock.calls.filter(([, , limit]) => limit === 1000);
        expect(glucoseReads).toHaveLength(1);
        store.destroy();
      });

      it("keeps a failed read failed when its re-read fails", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const { store, show } = await startOnPage();

        await show();

        expect(store.readFailed("glucose")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("clears the failure when a backfill brings readings", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();
        glucoseRead(() => Promise.resolve({ data: [reading] }));

        await store.performBackfillIfNeeded(true);

        expect(store.readFailed("glucose")).toBe(false);
        expect(store.entries.map((entry) => entry.sgv)).toEqual([120]);
        error.mockRestore();
        store.destroy();
      });

      it("clears the failure when a backfill finds no readings", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();
        glucoseRead(() => Promise.resolve({ data: [] }));

        await store.performBackfillIfNeeded(true);

        expect(store.readFailed("glucose")).toBe(false);
        error.mockRestore();
        store.destroy();
      });

      it("shows a live reading that arrives, and keeps the failure", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();

        store.handleDataUpdate({ data: [liveReading] });

        expect(store.currentEntry?._id).toBe("live-1");
        expect(store.readFailed("glucose")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("shows a reading that is created, and keeps the failure", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();

        store.handleCreate({ colName: "entries", doc: liveReading } as StorageEvent);
        await vi.advanceTimersByTimeAsync(100);

        expect(store.currentEntry?._id).toBe("live-1");
        expect(store.readFailed("glucose")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("keeps the failure when a reading already held arrives again", async () => {
        const store = await start();
        const held = store.entries[0];
        setListRead(store as unknown as RealtimeStore, "glucose", "failed");

        store.handleDataUpdate({ data: [held] });

        expect(store.readFailed("glucose")).toBe(true);
        store.destroy();
      });

      it("keeps a live reading that arrived while the re-read was in flight", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const { store, show } = await startOnPage();
        const reread = deferred<unknown>();
        glucoseRead(() => reread.promise);

        await show();
        store.handleDataUpdate({ data: [liveReading] });
        reread.resolve({ data: [reading] });
        await vi.advanceTimersByTimeAsync(0);

        expect(store.entries.map((entry) => entry.sgv)).toEqual([150, 120]);
        error.mockRestore();
        store.destroy();
      });
    });

    describe("the therapy state", () => {
      it("reads it as failed, and leaves the values null, when its read failed", async () => {
        const error = quiet();
        api.getCurrentTherapyState.mockRejectedValue(offline());
        const store = await start();

        expect(failedLists(store)).toEqual(["therapyState"]);
        expect(store.currentReservoir).toBeNull();
        expect(store.chartThresholds).toBeNull();
        error.mockRestore();
        store.destroy();
      });

      it("holds the reservoir, the link battery, their times and the thresholds it read", async () => {
        api.getCurrentTherapyState.mockResolvedValue({
          reservoir: 42,
          reservoirMills: 3_000,
          linkBatteryVoltage: 3.1,
          pumpValuesMills: 1_000,
          pumpLastReportedMills: 2_000,
          thresholds,
        });
        const store = await start();

        expect(store.currentReservoir).toBe(42);
        expect(store.reservoirMills).toBe(3_000);
        expect(store.currentLinkBatteryVoltage).toBe(3.1);
        expect(store.pumpValuesMills).toBe(1_000);
        expect(store.chartThresholds).toEqual(thresholds);
        store.destroy();
      });

      it("reads a refusal as loaded", async () => {
        const error = quiet();
        api.getCurrentTherapyState.mockRejectedValue(refusal(403));
        const store = await start();

        expect(failedLists(store)).toEqual([]);
        expect(error).not.toHaveBeenCalled();
        error.mockRestore();
        store.destroy();
      });

      it("reads a state the server has none of as loaded", async () => {
        api.getCurrentTherapyState.mockResolvedValue(null);
        const store = await start();

        expect(failedLists(store)).toEqual([]);
        store.destroy();
      });

      it("never reads it on a share host, so it is not failed", async () => {
        const store = makeStore("http://localhost", true);
        store.websocketClient.connect = vi.fn();
        store.websocketClient.prefetchTicket = vi.fn();
        const initialized = store.initialize();
        await vi.advanceTimersByTimeAsync(0);
        await initialized;

        expect(api.getCurrentTherapyState).not.toHaveBeenCalled();
        expect(store.readFailed("therapyState")).toBe(false);
        store.destroy();
      });

      it("reads again when the page returns to view, and holds the values", async () => {
        const error = quiet();
        api.getCurrentTherapyState.mockRejectedValue(offline());
        const { store, show } = await startOnPage();
        expect(store.readFailed("therapyState")).toBe(true);

        await show();
        expect(store.readFailed("therapyState")).toBe(true);
        api.getCurrentTherapyState.mockClear();
        api.getCurrentTherapyState.mockResolvedValue({ reservoir: 42, thresholds });
        await show();

        expect(store.readFailed("therapyState")).toBe(false);
        expect(store.currentReservoir).toBe(42);
        expect(store.chartThresholds).toEqual(thresholds);
        expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(1);
        error.mockRestore();
        store.destroy();
      });

      it("reads it once, with the backfill, when the page returns to view and it answered", async () => {
        const { store, show } = await startOnPage();
        api.getCurrentTherapyState.mockClear();

        await show();

        expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(1);
        store.destroy();
      });

      it("keeps the values and the answer through a later refresh that fails", async () => {
        const error = quiet();
        const store = await start();
        expect(store.currentReservoir).toBe(42);
        api.getCurrentTherapyState.mockRejectedValue(offline());

        await store.performBackfillIfNeeded(true);

        expect(store.readFailed("therapyState")).toBe(false);
        expect(store.currentReservoir).toBe(42);
        error.mockRestore();
        store.destroy();
      });

      it("clears the failure when a refresh answers", async () => {
        const error = quiet();
        api.getCurrentTherapyState.mockRejectedValueOnce(offline());
        const store = await start();
        api.getCurrentTherapyState.mockResolvedValue({ reservoir: 7 });

        await store.performBackfillIfNeeded(true);

        expect(store.readFailed("therapyState")).toBe(false);
        expect(store.currentReservoir).toBe(7);
        error.mockRestore();
        store.destroy();
      });
    });

    it("marks every list that never answered as failed when the starting reads throw", async () => {
      const error = quiet();
      api.getCurrentTherapyState.mockResolvedValue(null);
      api.emptyPage.mockImplementation(() => {
        throw new Error("synchronous");
      });
      const { store } = connectingStore();
      const initialized = store.initialize();
      await vi.advanceTimersByTimeAsync(0);
      await initialized;

      expect(failedLists(store)).toEqual([...READ_LISTS]);
      error.mockRestore();
      store.destroy();
    });
  });
});

describe("loadInitialGlucose", () => {
  const FROM = "2026-10-04T00:00:00.000Z";

  function clientWith(getTrusted: ReturnType<typeof vi.fn>) {
    return { getTrusted } as unknown as Parameters<typeof loadInitialGlucose>[0];
  }

  const readings = (...mgdl: number[]) => ({
    data: mgdl.map((value, i) => ({
      id: `r${value}`,
      legacyApiId: `r${value}`,
      mills: 1000 - i,
      mgdl: value,
    })),
  });

  it("asks only for the given window when it holds a full recent list", async () => {
    const window = readings(100, 101, 102, 103, 104, 105).data.slice(0, RECENT_READINGS);
    const getTrusted = vi.fn().mockResolvedValue({ data: window });

    const entries = await loadInitialGlucose(clientWith(getTrusted), FROM);

    expect(getTrusted).toHaveBeenCalledTimes(1);
    expect(getTrusted).toHaveBeenCalledWith(FROM, undefined, 1000);
    expect(entries).toHaveLength(RECENT_READINGS);
  });

  it("covers the sidebar sparkline's whole window, which draws from the store alone", async () => {
    const NOW = Date.parse("2026-10-10T12:00:00.000Z");
    const { glucoseFrom } = initialReadWindows(NOW);
    const FIVE_MINUTES = 5 * 60_000;
    const window = Array.from({ length: GLUCOSE_WINDOW_HOURS * 12 + 1 }, (_, i) => ({
      id: `r${i}`,
      legacyApiId: `r${i}`,
      mills: NOW - i * FIVE_MINUTES,
      mgdl: 100 + i,
    }));
    const getTrusted = vi.fn(async (from?: string) => ({
      data: window.filter((r) => r.mills >= Date.parse(from ?? "0")),
    }));

    const entries = await loadInitialGlucose(clientWith(getTrusted as never), glucoseFrom);

    expect(Math.min(...entries.map((e) => e.mills ?? 0))).toBe(
      NOW - GLUCOSE_WINDOW_HOURS * 3_600_000
    );
    expect(entries).toHaveLength(window.length);
  });

  it("tops up a window holding a single reading so the delta has a previous reading", async () => {
    const getTrusted = vi
      .fn()
      .mockResolvedValueOnce(readings(120))
      .mockResolvedValueOnce(readings(120, 115, 110));

    const entries = await loadInitialGlucose(clientWith(getTrusted), FROM);

    expect(getTrusted).toHaveBeenLastCalledWith(undefined, undefined, RECENT_READINGS);
    expect(entries.map((e) => e.sgv)).toEqual([120, 115, 110]);
  });

  it("keeps every window reading when the newest include ones outside it", async () => {
    const getTrusted = vi
      .fn()
      .mockResolvedValueOnce(readings(120, 118))
      .mockResolvedValueOnce(readings(130, 125, 122, 120, 118));

    const entries = await loadInitialGlucose(clientWith(getTrusted), FROM);

    expect(entries.map((e) => e.sgv).sort()).toEqual([118, 120, 122, 125, 130]);
  });

  it("falls back to the newest readings when the window is empty, so a tenant with only old readings has a current one", async () => {
    const getTrusted = vi
      .fn()
      .mockResolvedValueOnce({ data: [] })
      .mockResolvedValueOnce(readings(140));

    const entries = await loadInitialGlucose(clientWith(getTrusted), FROM);

    expect(entries.map((e) => e.sgv)).toEqual([140]);
  });

  it("rejects when the request fails, so a failed read is not a window with no readings", async () => {
    const getTrusted = vi.fn().mockRejectedValue(new Error("offline"));

    await expect(loadInitialGlucose(clientWith(getTrusted), FROM)).rejects.toThrow("offline");
  });

  it("reads a page without rows as no readings, in the window and in the top-up", async () => {
    const getTrusted = vi.fn().mockResolvedValueOnce({}).mockResolvedValueOnce({});

    await expect(loadInitialGlucose(clientWith(getTrusted), FROM)).resolves.toEqual([]);
    expect(getTrusted).toHaveBeenCalledTimes(2);
  });

  it("rejects when only the top-up request fails", async () => {
    const getTrusted = vi
      .fn()
      .mockResolvedValueOnce({ data: [] })
      .mockRejectedValueOnce(new Error("offline"));

    await expect(loadInitialGlucose(clientWith(getTrusted), FROM)).rejects.toThrow("offline");
  });
});
