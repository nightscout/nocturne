import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";

const api = vi.hoisted(() => ({
  getCurrentTherapyState: vi.fn(),
  apsGetAll: vi.fn(),
  emptyPage: vi.fn(),
  getProfileSummary: vi.fn(),
  emptyList: vi.fn(),
  getTrackerDefinitions: vi.fn(() => Promise.resolve([] as unknown[])),
  getActiveTrackerInstances: vi.fn(() => Promise.resolve([] as unknown[])),
  getLegacyFallbacks: vi.fn(() => Promise.resolve({ fallbacks: [], covered: [] } as unknown)),
}));

vi.mock("#lib/api/browser-clients.js", () => ({
  currentTherapyStateClient: () => ({ getCurrentTherapyState: api.getCurrentTherapyState }),
  apsSnapshotClient: () => ({ getAll: api.apsGetAll }),
  sensorGlucoseClient: () => ({ getTrusted: api.emptyPage }),
  bolusClient: () => ({ getAll: api.emptyPage }),
  carbIntakeClient: () => ({ getAll: api.emptyPage }),
  bgCheckClient: () => ({ getAll: api.emptyPage }),
  noteClient: () => ({ getAll: api.emptyPage }),
  deviceEventClient: () => ({ getAll: api.emptyPage }),
  profileClient: () => ({ getProfileSummary: api.getProfileSummary }),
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

import { toast } from "svelte-sonner";
import {
  READ_LISTS,
  RECENT_READINGS,
  RealtimeStore,
  loadInitialGlucose,
  sensorGlucoseToEntry,
} from "./realtime-store.svelte";
import { GLUCOSE_WINDOW_HOURS, initialReadWindows } from "./initial-reads";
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
  backfillCursor: number;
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
    | "connectionPresentation"
    | "currentReservoir"
    | "currentLinkBatteryVoltage"
    | "chartThresholds"
    | "entries"
    | "boluses"
    | "notes"
    | "currentEntry"
    | "bgDelta"
    | "previousBG"
    | "direction"
    | "syncProgressByConnector"
    | "trackerInstances"
    | "trackerDefinitions"
    | "legacyFallbacks"
    | "legacyCoverage"
    | "apsSnapshots"
    | "carbIntakes"
    | "bgChecks"
    | "deviceEvents"
    | "treatmentRevision"
    | "profile"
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
    api.apsGetAll.mockResolvedValue({ data: [] });
    api.emptyPage.mockResolvedValue({ data: [] });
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
    api.apsGetAll.mockResolvedValue({ data: [] });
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
    expect(api.apsGetAll).toHaveBeenCalledTimes(1);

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
    api.apsGetAll.mockResolvedValue({ data: [] });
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
    api.apsGetAll.mockResolvedValue({ data: [] });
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
    expect(store.bgDelta).toBe(30);

    store.destroy();
  });
});

describe("RealtimeStore delta", () => {
  it("is null for a lone reading that carries no delta", () => {
    const store = makeStore();
    store.entries = [{ _id: "only", type: "sgv", sgv: 142, mills: 1_000 }];

    expect(store.previousBG).toBeNull();
    expect(store.bgDelta).toBeNull();

    store.destroy();
  });

  it("is the delta the lone reading carries", () => {
    const store = makeStore();
    store.entries = [{ _id: "only", type: "sgv", sgv: 142, mills: 1_000, delta: 6 }];

    expect(store.bgDelta).toBe(6);

    store.destroy();
  });

  it("is the gap to the previous reading when none is carried", () => {
    const store = makeStore();
    store.entries = [
      { _id: "older", type: "sgv", sgv: 142, mills: 1_000 },
      { _id: "newer", type: "sgv", sgv: 130, mills: 2_000 },
    ];

    expect(store.bgDelta).toBe(-12);

    store.destroy();
  });

  it("is null with no readings", () => {
    const store = makeStore();
    store.entries = [];

    expect(store.bgDelta).toBeNull();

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

  it("creates, updates and deletes an APS snapshot by id", () => {
    const store = makeStore();
    const device = (doc: object): StorageEvent => ({
      colName: "device",
      recordType: "apsSnapshot",
      doc,
    });

    store.handleCreate(device({ id: "a1", iob: 1.2, mills: minutesAgo(5) }));
    expect(store.apsSnapshots).toEqual([{ id: "a1", iob: 1.2, mills: minutesAgo(5) }]);

    store.handleUpdate(device({ id: "a1", iob: 0.8, mills: minutesAgo(5) }));
    expect(store.apsSnapshots).toEqual([{ id: "a1", iob: 0.8, mills: minutesAgo(5) }]);

    store.handleDelete({ colName: "device", recordType: "apsSnapshot", id: "a1", doc: {} });
    expect(store.apsSnapshots).toEqual([]);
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

    const restore = store.markNotificationsRead((n) => n.shownInBell);

    expect(store.inAppNotifications.map((n) => [n.id, Boolean(n.readAt)])).toEqual([
      ["shown", true],
      ["hidden", false],
    ]);
    restore();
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
    api.emptyList.mockReturnValueOnce(first).mockResolvedValue([]);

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
    api.apsGetAll.mockResolvedValue({ data: [] });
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
    api.apsGetAll.mockResolvedValue({ data: [] });
    const info: ConnectionInfo = { clientId: "socket", serverTime: "", version: "" };

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);
    expect(store.trackerHistoryRevision).toBe(0);

    store.websocketClient.eventHandlers.connect?.(info);
    await vi.advanceTimersByTimeAsync(0);

    expect(store.trackerHistoryRevision).toBe(1);

    store.destroy();
  });

  it("does not re-read the trackers on a backfill alone", async () => {
    const store = makeStore();
    api.emptyPage.mockResolvedValue({ data: [] });
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.apsGetAll.mockResolvedValue({ data: [] });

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
    api.apsGetAll.mockResolvedValue({ data: [] });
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
    api.getProfileSummary.mockResolvedValue(null);
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.apsGetAll.mockResolvedValue({ data: [] });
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

    it("keeps the newest 50 of the APS snapshots", async () => {
      api.apsGetAll.mockResolvedValue({ data: rows(60, care) });
      const store = await start();

      expect(store.apsSnapshots.map((snapshot) => snapshot.id)).toEqual(ids("r", 0, 50));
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
    const heldAt = (count: number, offset: number) =>
      rows(count, (i, mills) => ({ id: `h${i}`, mills: mills - offset }));

    it("keeps the newest 500 of a care list, dropping the oldest held rows", async () => {
      const store = makeStore();
      store.boluses = heldAt(500, 10_000) as typeof store.boluses;
      const fresh = rows(10, (i, mills) => ({ id: `n${i}`, mills }));
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 500 ? fresh : [] })
      );

      await store.performBackfillIfNeeded(true);

      expect(store.boluses).toHaveLength(500);
      expect(store.boluses.slice(0, 10).map((bolus) => bolus.id)).toEqual(ids("n", 0, 10));
      expect(store.boluses[499].id).toBe("h489");
      store.destroy();
    });

    it("keeps the newest 50 of the APS snapshots", async () => {
      const store = makeStore();
      store.apsSnapshots = heldAt(50, 10_000) as typeof store.apsSnapshots;
      api.apsGetAll.mockResolvedValue({
        data: rows(5, (i, mills) => ({ id: `n${i}`, mills })),
      });

      await store.performBackfillIfNeeded(true);

      expect(store.apsSnapshots).toHaveLength(50);
      expect(store.apsSnapshots.slice(0, 5).map((snapshot) => snapshot.id)).toEqual(ids("n", 0, 5));
      expect(store.apsSnapshots[49].id).toBe("h44");
      store.destroy();
    });

    it("keeps the newest 1000 of the readings", async () => {
      const store = makeStore();
      store.entries = rows(1000, (i, mills) => ({
        _id: `h${i}`,
        type: "sgv",
        sgv: 100,
        mills: mills - 10_000,
      }));
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 1000 ? rows(10, reading) : [] })
      );

      await store.performBackfillIfNeeded(true);

      expect(store.entries).toHaveLength(1000);
      expect(store.entries[0].mills).toBe(BASE);
      expect(store.entries[999].mills).toBe(BASE - 10_000 - 989_000);
      store.destroy();
    });

    it("counts the rows it added, not the rows the cap dropped", async () => {
      const store = makeStore();
      store.boluses = heldAt(500, 10_000) as typeof store.boluses;
      api.emptyPage
        .mockResolvedValueOnce({ data: [] })
        .mockResolvedValueOnce({ data: rows(3, (i, mills) => ({ id: `n${i}`, mills })) });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).toHaveBeenCalledWith("Synced 3 missed data points");
      store.destroy();
    });

    it("counts every list's new rows and holds them in that list", async () => {
      const store = makeStore();
      const some = (count: number, prefix: string) =>
        rows(count, (i, mills) => ({ id: `${prefix}${i}`, mills, mgdl: 100 + i }));
      api.emptyPage
        .mockResolvedValueOnce({ data: some(1, "e") })
        .mockResolvedValueOnce({ data: some(2, "b") })
        .mockResolvedValueOnce({ data: some(3, "c") })
        .mockResolvedValueOnce({ data: some(4, "g") })
        .mockResolvedValueOnce({ data: some(5, "n") })
        .mockResolvedValueOnce({ data: some(6, "d") });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).toHaveBeenCalledWith("Synced 21 missed data points");
      expect(store.entries).toHaveLength(1);
      expect(store.boluses).toHaveLength(2);
      expect(store.carbIntakes).toHaveLength(3);
      expect(store.bgChecks).toHaveLength(4);
      expect(store.notes).toHaveLength(5);
      expect(store.deviceEvents).toHaveLength(6);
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
      const store = makeStore();
      const held = heldAt(5, 0);
      store.boluses = held as typeof store.boluses;
      api.emptyPage.mockResolvedValueOnce({ data: [] }).mockResolvedValueOnce({ data: held });

      await store.performBackfillIfNeeded(true);

      expect(toast.success).not.toHaveBeenCalled();
      store.destroy();
    });
  });

  describe("when the latest snapshots are read", () => {
    it("leaves the held array in place when it holds them all", async () => {
      const store = makeStore() as TestStore & { refreshLatestApsSnapshot(): Promise<void> };
      const held = rows(3, care);
      store.apsSnapshots = held as typeof store.apsSnapshots;
      api.apsGetAll.mockResolvedValue({ data: rows(3, care) });

      await store.refreshLatestApsSnapshot();

      expect(store.apsSnapshots).toBe(held);
      store.destroy();
    });

    it("adds the ones it does not hold, newest first, within the cap", async () => {
      const store = makeStore() as TestStore & { refreshLatestApsSnapshot(): Promise<void> };
      store.apsSnapshots = rows(50, (i, mills) => ({
        id: `h${i}`,
        mills: mills - 10_000,
      })) as typeof store.apsSnapshots;
      api.apsGetAll.mockResolvedValue({ data: rows(2, care) });

      await store.refreshLatestApsSnapshot();

      expect(store.apsSnapshots).toHaveLength(50);
      expect(store.apsSnapshots.slice(0, 2).map((snapshot) => snapshot.id)).toEqual(["r0", "r1"]);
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

describe("RealtimeStore backfill cursor", () => {
  const NOW = Date.parse("2026-10-20T12:00:00Z");
  const MINUTE = 60_000;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    api.getCurrentTherapyState.mockResolvedValue({ reservoir: null });
    api.apsGetAll.mockResolvedValue({ data: [] });
    api.emptyPage.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.clearAllMocks();
  });

  /** A store whose cursor and liveness clock sit `minutes` in the past, then 1 minute passes. */
  function idleStore(minutes: number): TestStore {
    const store = makeStore();
    store.backfillCursor = NOW - minutes * MINUTE;
    store.lastEventReceived = NOW - minutes * MINUTE;
    vi.setSystemTime(NOW + MINUTE);
    return store;
  }

  /** The `from` the first range query of the last backfill was given. */
  const queriedFrom = () => Date.parse(api.emptyPage.mock.calls[0][0]);

  it.each([
    ["legacy treatments create", { colName: "treatments", doc: { _id: "t1", mills: NOW } }],
    [
      "unheld tempBasal create",
      { colName: "care", recordType: "tempBasal", doc: { id: "tb", mills: NOW } },
    ],
    [
      "unheld sensorGlucose create",
      { colName: "glucose", recordType: "sensorGlucose", doc: { id: "s", mills: NOW } },
    ],
  ] as [string, StorageEvent][])(
    "keeps the cursor still but the store live on a %s",
    (_name, event) => {
      const store = idleStore(10);
      const cursor = store.backfillCursor;

      store.handleCreate(event);

      expect(store.backfillCursor).toBe(cursor);
      expect(store.lastEventReceived).toBe(Date.now());
      store.destroy();
    }
  );

  it("moves the cursor when a bolus is merged", () => {
    const store = idleStore(10);

    store.handleCreate({
      colName: "care",
      recordType: "bolus",
      doc: { id: "b1", insulin: 1, mills: NOW },
    });

    expect(store.backfillCursor).toBe(Date.now());
    store.destroy();
  });

  it("keeps the cursor still for a bolus outside the store's window", () => {
    const store = idleStore(10);
    const cursor = store.backfillCursor;

    store.handleCreate({
      colName: "care",
      recordType: "bolus",
      doc: { id: "old", insulin: 1, mills: NOW - 48 * 60 * MINUTE },
    });

    expect(store.backfillCursor).toBe(cursor);
    store.destroy();
  });

  it("moves the cursor when a device status is merged, and not for one already held", () => {
    const store = idleStore(10);
    const status = { colName: "devicestatus", doc: { _id: "d1", mills: NOW, pump: {} } };

    store.handleCreate(status);
    const merged = store.backfillCursor;
    vi.setSystemTime(NOW + 5 * MINUTE);
    store.handleCreate(status);

    expect(merged).toBe(NOW + MINUTE);
    expect(store.backfillCursor).toBe(merged);
    store.destroy();
  });

  it("moves the cursor when a live data update adds a reading", () => {
    const store = idleStore(10);

    store.handleDataUpdate({ data: [{ _id: "e1", type: "sgv", sgv: 100, mills: NOW }] });

    expect(store.backfillCursor).toBe(Date.now());
    store.destroy();
  });

  it("skips an unforced backfill after an event that merged nothing, since the store is live", async () => {
    const store = idleStore(10);

    store.handleCreate({ colName: "treatments", doc: { _id: "t1", mills: NOW } });
    await store.performBackfillIfNeeded();

    expect(api.emptyPage).not.toHaveBeenCalled();
    store.destroy();
  });

  it("fetches a treatment stamped just before an unrelated event", async () => {
    const store = idleStore(30);
    store.entries = [{ _id: "e0", type: "sgv", sgv: 100, mills: NOW - 30 * MINUTE }];
    const eventAt = Date.now();
    store.handleCreate({ colName: "treatments", doc: { _id: "t1", mills: eventAt } });
    const missed = { id: "b-missed", mills: eventAt - 5_000 };
    api.emptyPage.mockImplementation(async (from: string, _to: string, limit: number) => ({
      data: limit === 500 && missed.mills >= Date.parse(from) ? [missed] : [],
    }));

    await store.performBackfillIfNeeded(true);

    expect(store.boluses.map((bolus) => bolus.id)).toEqual(["b-missed"]);
    expect(queriedFrom()).toBeLessThan(missed.mills);
    store.destroy();
  });

  it("starts a margin before the cursor", async () => {
    const store = idleStore(10);
    store.entries = [{ _id: "e0", type: "sgv", sgv: 100, mills: NOW }];

    await store.performBackfillIfNeeded(true);

    expect(queriedFrom()).toBe(NOW - 10 * MINUTE - 2 * MINUTE);
    store.destroy();
  });

  it("starts from the newest held record when it is older than the cursor", async () => {
    const store = idleStore(10);
    store.notes = [{ id: "n1", mills: NOW - 40 * MINUTE }] as typeof store.notes;
    store.boluses = [{ id: "b1", mills: NOW - 20 * MINUTE }] as typeof store.boluses;

    await store.performBackfillIfNeeded(true);

    expect(queriedFrom()).toBe(NOW - 20 * MINUTE - 2 * MINUTE);
    store.destroy();
  });

  it("backfills an empty store from the 24 hour floor", async () => {
    const store = idleStore(10);

    await store.performBackfillIfNeeded(true);

    expect(queriedFrom()).toBe(Date.now() - 24 * 60 * MINUTE);
    store.destroy();
  });

  it("moves the cursor when an update merges an unheld bolus", () => {
    const store = idleStore(10);

    store.handleUpdate({
      colName: "care",
      recordType: "bolus",
      doc: { id: "b1", insulin: 1, mills: NOW },
    });

    expect(store.boluses.map((bolus) => bolus.id)).toEqual(["b1"]);
    expect(store.backfillCursor).toBe(Date.now());
    store.destroy();
  });

  it("moves the cursor when an apsSnapshot is created", () => {
    const store = idleStore(10);

    store.handleCreate({
      colName: "device",
      recordType: "apsSnapshot",
      doc: { id: "a1", iob: 1, mills: NOW },
    });

    expect(store.apsSnapshots).toHaveLength(1);
    expect(store.backfillCursor).toBe(Date.now());
    store.destroy();
  });

  it("moves the cursor when the batched entry creates flush", () => {
    const store = idleStore(10);
    const cursor = store.backfillCursor;

    store.handleCreate({
      colName: "entries",
      doc: { _id: "e1", type: "sgv", sgv: 100, mills: NOW },
    });
    expect(store.backfillCursor).toBe(cursor);
    vi.advanceTimersByTime(1_000);

    expect(store.entries).toHaveLength(1);
    expect(store.backfillCursor).toBeGreaterThan(cursor);
    store.destroy();
  });

  it("never starts before the 24 hour floor", async () => {
    const store = idleStore(60 * 48);

    await store.performBackfillIfNeeded(true);

    expect(queriedFrom()).toBe(Date.now() - 24 * 60 * MINUTE);
    store.destroy();
  });

  it("sets the cursor to the instant the backfill began, not to when it ended", async () => {
    const store = idleStore(10);
    const began = Date.now();
    api.emptyPage.mockImplementation(async () => {
      vi.setSystemTime(began + 30_000);
      return { data: [] };
    });

    await store.performBackfillIfNeeded(true);

    expect(store.backfillCursor).toBe(began);
    store.destroy();
  });
});

describe("RealtimeStore starting reads", () => {
  const reading = { id: "sg-1", mills: 1_000, mgdl: 120 };
  const snapshot = { id: "aps-1", mills: 1_000 };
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
    api.apsGetAll.mockResolvedValue({ data: [snapshot] });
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
    api.getProfileSummary.mockResolvedValue(null);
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
    api.getProfileSummary.mockResolvedValue(null);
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
    const profile = deferred<null>();
    api.getProfileSummary.mockReturnValue(profile.promise);
    const { store, connect } = connectingStore();

    void store.initialize();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.currentReadingLoaded).toBe(true);
    expect(store.currentEntry?.sgv).toBe(120);
    expect(store.apsSnapshots).toEqual([snapshot]);
    expect(store.currentReservoir).toBe(42);
    expect(store.chartThresholds).toEqual(thresholds);
    expect(store.isReady).toBe(false);
    expect(store.boluses).toEqual([]);
    expect(connect).not.toHaveBeenCalled();

    profile.resolve(null);
    await vi.advanceTimersByTimeAsync(0);
    store.destroy();
  });

  it("applies the other reads in a later task, then marks the store ready and connects", async () => {
    const profile = deferred<{ units: string } | null>();
    api.getProfileSummary.mockReturnValue(profile.promise);
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    profile.resolve({ units: "mg/dL" });
    await drainMicrotasks();

    expect(store.boluses).toEqual([]);
    expect(store.isReady).toBe(false);
    expect(connect).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.boluses).toEqual([record]);
    expect(store.profile).toEqual({ units: "mg/dL" });
    expect(store.isReady).toBe(true);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  it("applies the current reading in an earlier task than the rest when everything lands at once", async () => {
    api.getProfileSummary.mockResolvedValue(null);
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
    api.getProfileSummary.mockResolvedValue(null);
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
    api.getProfileSummary.mockResolvedValue(null);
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
    api.getProfileSummary.mockRejectedValue(new Error("offline"));
    api.emptyList.mockRejectedValue(new Error("offline"));
    const { store, connect } = connectingStore();

    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    await initialized;

    expect(store.isReady).toBe(true);
    expect(store.currentReadingLoaded).toBe(true);
    expect(store.profile).toBeNull();
    expect(store.boluses).toEqual([record]);
    expect(connect).toHaveBeenCalledTimes(1);
    store.destroy();
  });

  describe("what a list's first read answered", () => {
    const quiet = () => vi.spyOn(console, "error").mockImplementation(() => {});
    const offline = () => new Error("offline");
    const refusal = (status: number) => new ApiException("Refused", status, "", {}, null);
    const failedLists = (store: TestStore) => READ_LISTS.filter((list) => store.readFailed(list));
    const setFailed = (store: TestStore, list: (typeof READ_LISTS)[number]) =>
      ((store as unknown as { failed: Record<string, boolean> }).failed[list] = true);
    /** The day-record lists in the order the first load reads them. */
    const RECORD_LISTS = ["boluses", "carbIntakes", "bgChecks", "notes", "deviceEvents"] as const;
    const ROW_LISTS = [...RECORD_LISTS, "apsSnapshots"] as const;

    async function start(): Promise<TestStore> {
      api.getProfileSummary.mockResolvedValue(null);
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

    /** Fails the first load of every day-record list and of the APS snapshots. */
    function failRowReads(): void {
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        limit === 1000 || limit === RECENT_READINGS
          ? Promise.resolve({ data: [reading] })
          : Promise.reject(offline())
      );
      api.apsGetAll.mockRejectedValue(offline());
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
      ["apsSnapshots", "apsSnapshots", () => api.apsGetAll.mockRejectedValue(offline())],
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
      expect(store.apsSnapshots).toEqual([snapshot]);
      store.destroy();
    });

    it("reads a page without rows as an empty list, on the first read and in a backfill", async () => {
      api.emptyPage.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve(limit === 1000 ? { data: [reading] } : {})
      );
      api.apsGetAll.mockResolvedValue({});
      const store = await start();
      expect(failedLists(store)).toEqual([]);

      await store.performBackfillIfNeeded(true);

      for (const list of RECORD_LISTS) expect(store[list]).toEqual([]);
      expect(store.apsSnapshots).toEqual([]);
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
      [
        "apsSnapshots",
        403,
        () => api.apsGetAll.mockRejectedValue(refusal(403)),
        (s: TestStore) => s.apsSnapshots,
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
      api.getProfileSummary.mockResolvedValue(null);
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
      expect([...failedLists(store)].sort()).toEqual([...ROW_LISTS].sort());
      api.emptyPage.mockResolvedValue({ data: [record] });
      api.apsGetAll.mockResolvedValue({ data: [snapshot] });

      await store.performBackfillIfNeeded(true);

      expect(failedLists(store)).toEqual([]);
      expect(store.boluses).toEqual([record]);
      error.mockRestore();
      store.destroy();
    });

    it("keeps each failed record list through a backfill that brings no rows", async () => {
      const error = quiet();
      failRowReads();
      const store = await start();
      api.emptyPage.mockResolvedValue({ data: [] });
      api.apsGetAll.mockResolvedValue({ data: [] });

      await store.performBackfillIfNeeded(true);

      expect([...failedLists(store)].sort()).toEqual([...ROW_LISTS].sort());
      error.mockRestore();
      store.destroy();
    });

    it("merges what the other backfill reads bring when the record reads fail", async () => {
      const store = await start();
      api.emptyPage.mockRejectedValue(offline());
      const missed = { id: "aps-2", mills: 2_000 };
      api.apsGetAll.mockResolvedValue({ data: [missed] });

      await store.performBackfillIfNeeded(true);

      expect(store.boluses).toEqual([record]);
      expect(store.apsSnapshots).toContainEqual(missed);
      store.destroy();
    });

    describe("a backfill that fails", () => {
      /**
       * The emptyPage reads of one backfill, in the order it starts them: glucose, then the
       * records.
       */
      const BACKFILL_ORDER = ["glucose", ...RECORD_LISTS] as const;

      /** Fails the backfill's read of one list and answers the rest with `rows`. */
      function failBackfillRead(list: (typeof BACKFILL_ORDER)[number] | "apsSnapshots", rows = []) {
        let read = 0;
        api.emptyPage.mockImplementation(() =>
          BACKFILL_ORDER[read++] === list
            ? Promise.reject(offline())
            : Promise.resolve({ data: rows })
        );
        api.apsGetAll.mockImplementation(() =>
          list === "apsSnapshots" ? Promise.reject(offline()) : Promise.resolve({ data: rows })
        );
      }

      it.each([...BACKFILL_ORDER, "apsSnapshots"] as const)(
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
        api.apsGetAll.mockResolvedValue({ data: [] });

        await store.performBackfillIfNeeded(true);

        expect(store.carbIntakes).toContainEqual(missed);
        expect(error).toHaveBeenCalledWith("Failed to load boluses backfill:", expect.any(Error));
        expect(toast.success).toHaveBeenCalledWith("Synced 1 missed data points");
        error.mockRestore();
        store.destroy();
      });

      it.each([401, 403])(
        "reads a %i refusal as loaded and empty, and logs nothing",
        async (status) => {
          const error = quiet();
          const store = await start();
          api.emptyPage.mockRejectedValue(refusal(status));
          api.apsGetAll.mockRejectedValue(refusal(status));

          await store.performBackfillIfNeeded(true);

          expect(failedLists(store)).toEqual([]);
          expect(error).not.toHaveBeenCalled();
          expect(toast.success).not.toHaveBeenCalled();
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
        api.apsGetAll.mockResolvedValue({ data: [] });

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
        // A note dated now keeps the backfill to minutes, so only the re-read reaches a day back.
        store.handleCreate({
          recordType: "note",
          doc: { id: "n-now", mills: Date.now() },
        } as StorageEvent);
        api.emptyPage.mockClear();
        const isOneDayRead = (from: unknown) =>
          Date.now() - Date.parse(String(from)) > 12 * 3_600_000;
        api.emptyPage.mockImplementation((from: unknown) =>
          Promise.resolve({ data: isOneDayRead(from) ? [record] : [] })
        );
        api.apsGetAll.mockResolvedValue({ data: [] });

        await show();

        expect(api.emptyPage.mock.calls.some(([from]) => isOneDayRead(from))).toBe(true);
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
      ["apsSnapshot", "apsSnapshots"],
    ] as const)("clears only the failed list a %s event lands in", async (recordType, list) => {
      const error = quiet();
      failRowReads();
      const store = await start();

      store.handleCreate({ recordType, doc: { id: "r-1", mills: Date.now() } } as StorageEvent);

      expect([...failedLists(store)].sort()).toEqual(
        ROW_LISTS.filter((other) => other !== list).sort()
      );
      error.mockRestore();
      store.destroy();
    });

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

      it("clears when an event brings a row it did not hold", async () => {
        const error = quiet();
        const store = await startBackfillFailed();

        store.handleCreate({
          recordType: "bolus",
          doc: { id: "b-2", mills: Date.now() },
        } as StorageEvent);

        expect(store.readFailed("boluses")).toBe(false);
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
        setFailed(store, "glucose");
        setFailed(store, "boluses");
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

      it("clears both when it brings a row each lacked", async () => {
        const store = await startFailedHoldingOneEach();

        store.handleDataUpdate({
          data: [{ _id: "live-2", type: "sgv", sgv: 151, mills: Date.now() }],
        });
        store.handleCreate({
          recordType: "bolus",
          doc: { id: "b-2", mills: Date.now() },
        } as StorageEvent);

        expect(stillFailed(store)).toEqual([false, false]);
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
      store.websocketClient.eventHandlers.notificationArchived?.(pushed("n-3"));

      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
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
      api.apsGetAll.mockRejectedValueOnce(offline());
      const { store, show } = await startOnPage();
      api.emptyList.mockResolvedValue([pushed("n-1")]);
      // The backfill reads the newest 20 snapshots; only the re-read asks for the day's 50.
      api.apsGetAll.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        Promise.resolve({ data: limit === 50 ? [snapshot] : [] })
      );

      await show();

      expect(failedLists(store)).toEqual([]);
      expect(store.inAppNotifications.map((n) => n.id)).toEqual(["n-1"]);
      expect(store.apsSnapshots).toEqual([snapshot]);
      error.mockRestore();
      store.destroy();
    });

    it("keeps a push and a mark-read when a newer read loaded the notifications before the re-read lands", async () => {
      const error = quiet();
      api.emptyList.mockRejectedValueOnce(offline());
      const { store, show } = await startOnPage();
      const reread = deferred<InAppNotificationDto[]>();
      api.emptyList
        .mockReturnValueOnce(reread.promise)
        .mockResolvedValueOnce([pushed("n-0"), pushed("n-1")]);

      await show();
      store.websocketClient.eventHandlers.notificationUpdated?.(pushed("n-1"));
      await vi.advanceTimersByTimeAsync(0);
      expect(store.readFailed("notifications")).toBe(false);
      store.markNotificationsRead((n) => n.id === "n-1");
      reread.resolve([pushed("n-0")]);
      await vi.advanceTimersByTimeAsync(0);

      expect(store.inAppNotifications.map((n) => [n.id, Boolean(n.readAt)])).toEqual([
        ["n-0", false],
        ["n-1", true],
      ]);
      error.mockRestore();
      store.destroy();
    });

    it("does not re-read a list that loaded", async () => {
      const { store, show } = await startOnPage();
      expect(api.emptyList).toHaveBeenCalledTimes(1);

      await show();

      expect(api.emptyList).toHaveBeenCalledTimes(1);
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
      api.apsGetAll.mockRejectedValueOnce(offline());
      const { store, show } = await startOnPage();
      const reread = deferred<{ data: unknown[] }>();
      const live = { id: "aps-2", mills: Date.now() };
      api.apsGetAll.mockImplementation((_from: unknown, _to: unknown, limit: number) =>
        limit === 50 ? reread.promise : Promise.resolve({ data: [] })
      );

      await show();
      store.handleCreate({ recordType: "apsSnapshot", doc: live } as StorageEvent);
      reread.resolve({ data: [snapshot, live] });
      await vi.advanceTimersByTimeAsync(0);

      expect(store.apsSnapshots.map((s) => s.id)).toEqual(["aps-2", "aps-1"]);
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
        expect(error).toHaveBeenCalledWith("Failed to load glucose readings:", expect.any(Error));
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
        // The backfill the same return starts asks first; only the re-read answers.
        api.emptyPage.mockRejectedValueOnce(offline());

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

      it("keeps the failure when a backfill brings nothing", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();
        glucoseRead(() => Promise.resolve({ data: [] }));

        await store.performBackfillIfNeeded(true);

        expect(store.readFailed("glucose")).toBe(true);
        error.mockRestore();
        store.destroy();
      });

      it("clears the failure when a live reading arrives", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();

        store.handleDataUpdate({ data: [liveReading] });

        expect(store.readFailed("glucose")).toBe(false);
        error.mockRestore();
        store.destroy();
      });

      it("clears the failure when a reading is created", async () => {
        const error = quiet();
        glucoseRead(() => Promise.reject(offline()));
        const store = await start();

        store.handleCreate({ colName: "entries", doc: liveReading } as StorageEvent);
        await vi.advanceTimersByTimeAsync(100);

        expect(store.readFailed("glucose")).toBe(false);
        error.mockRestore();
        store.destroy();
      });

      it("keeps the failure when a reading already held arrives again", async () => {
        const store = await start();
        const held = store.entries[0];
        setFailed(store, "glucose");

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

      it("holds the reservoir, the link battery and the thresholds it read", async () => {
        api.getCurrentTherapyState.mockResolvedValue({
          reservoir: 42,
          linkBatteryVoltage: 3.1,
          thresholds,
        });
        const store = await start();

        expect(store.currentReservoir).toBe(42);
        expect(store.currentLinkBatteryVoltage).toBe(3.1);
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
        api.getProfileSummary.mockResolvedValue(null);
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
        expect(api.getCurrentTherapyState).toHaveBeenCalledTimes(2);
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
      api.getProfileSummary.mockResolvedValue(null);
      api.getCurrentTherapyState.mockResolvedValue(null);
      api.apsGetAll.mockResolvedValue({ data: [] });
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
