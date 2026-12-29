import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type {
  BasalInjection,
  Bolus,
  CarbIntake,
  SensorGlucose,
  TrackerInstanceDto,
} from "#lib/api/index.js";

type Listener = (...args: unknown[]) => void;

/** The Socket.IO socket the store opens, whose server the test plays. */
class FakeSocket {
  connected = false;
  id = "socket";
  private readonly listeners = new Map<string, Listener>();

  constructor(private readonly options: { auth: (cb: (data: unknown) => void) => void }) {}

  on(event: string, listener: Listener) {
    this.listeners.set(event, listener);
    return this;
  }

  connect() {
    this.options.auth(() => {
      this.connected = true;
      this.receive("connect");
    });
    return this;
  }

  disconnect() {
    this.connected = false;
    return this;
  }

  /** An event from the bridge. One the page does not listen to is lost, as with Socket.IO. */
  receive(event: string, ...args: unknown[]) {
    this.listeners.get(event)?.(...args);
  }

  drop() {
    this.connected = false;
    this.receive("disconnect", "transport close");
  }
}

let socket: FakeSocket;
const opened = vi.hoisted(() => vi.fn());
vi.mock("socket.io-client", () => ({
  io: (_url: string, options: ConstructorParameters<typeof FakeSocket>[0]) => {
    opened();
    socket = new FakeSocket(options);
    return socket.connect();
  },
}));

/** What the API serves; a read answers from it as the server would. */
const served = vi.hoisted(() => ({
  readings: [] as SensorGlucose[],
  boluses: [] as Bolus[],
  definitions: [] as unknown[],
  instances: [] as unknown[],
  reads: 0,
  offline: false,
}));

vi.mock("#lib/api/browser-clients.js", () => {
  const page =
    <T extends { id?: string; mills?: number }>(rows: () => T[]) =>
    async (from: string | undefined, to: string | undefined, limit: number) => {
      served.reads++;
      if (served.offline) throw new TypeError("Failed to fetch");
      const [start, end] = [from ? Date.parse(from) : 0, to ? Date.parse(to) : Infinity];
      const data = rows()
        .filter(({ mills = 0 }) => mills >= start && mills <= end)
        .sort((a, b) => b.mills! - a.mills! || (a.id! < b.id! ? 1 : -1))
        .slice(0, limit);
      return { data: structuredClone(data) };
    };
  const none = { getAll: async () => ({ data: [] }) };
  return {
    currentTherapyStateClient: () => ({ getCurrentTherapyState: async () => null }),
    sensorGlucoseClient: () => ({ getTrusted: page(() => served.readings) }),
    bolusClient: () => ({ getAll: page(() => served.boluses) }),
    carbIntakeClient: () => none,
    bgCheckClient: () => none,
    noteClient: () => none,
    deviceEventClient: () => none,
    basalInjectionClient: () => none,
    trackersClient: () => ({
      getDefinitions: async () => served.definitions,
      getActiveInstances: async () => served.instances,
    }),
    notificationsClient: () => ({ getNotifications: async () => [] }),
    trackerLegacyFallbacksClient: () => ({
      getLegacyFallbacks: async () => ({ fallbacks: [], covered: [] }),
    }),
  };
});

vi.mock("svelte-sonner", () => ({
  toast: { success: vi.fn(), error: vi.fn(), warning: vi.fn(), info: vi.fn() },
}));
const closed = vi.hoisted(() => vi.fn());
vi.mock("./alert-notifications.svelte", () => ({
  raiseAlertNotification: vi.fn(),
  closeAlertNotification: closed,
}));
const alarm = vi.hoisted(() => ({ trigger: vi.fn(), clear: vi.fn(() => true) }));
vi.mock("#lib/stores/alarm-state.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/alarm-state.svelte.js")>()),
  ...alarm,
}));

import { toast } from "svelte-sonner";
import { RealtimeStore } from "./realtime-store.svelte";
import { setListRead } from "#lib/test-stubs/test-realtime-store.js";

const NOW = Date.parse("2026-10-20T12:00:00Z");
const MINUTE = 60_000;

const stores: RealtimeStore[] = [];
const page = {
  visibilityState: "visible",
  addEventListener: vi.fn(),
  removeEventListener: vi.fn(),
};
const win = { addEventListener: vi.fn(), removeEventListener: vi.fn() };

/** Fires what `target`'s own listeners for `event` do, as the browser would. */
const fire = (target: typeof win, event: string) => {
  for (const [name, listener] of target.addEventListener.mock.calls) {
    if (name === event) (listener as Listener)();
  }
};

async function openPage({ shareHost = false } = {}): Promise<RealtimeStore> {
  const store = new RealtimeStore({
    url: "http://localhost",
    shareHost,
    reconnectAttempts: Infinity,
    reconnectDelay: 1_000,
    maxReconnectDelay: 30_000,
    pingTimeout: 0,
    pingInterval: 0,
  });
  stores.push(store);
  const opening = store.initialize();
  await vi.advanceTimersByTimeAsync(1_000);
  await opening;
  await vi.advanceTimersByTimeAsync(0);
  expect(store.isConnected).toBe(!shareHost);
  return store;
}

/** Long enough for a burst of creates to be applied and a backfill to land. */
const settle = () => vi.advanceTimersByTimeAsync(1_000);

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(NOW);
  Object.assign(served, {
    readings: [],
    boluses: [],
    definitions: [],
    instances: [],
    reads: 0,
    offline: false,
  });
  page.visibilityState = "visible";
  vi.stubGlobal("document", page);
  vi.stubGlobal("window", win);
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => ({ ok: true, json: async () => ({ token: "ticket" }) }))
  );
  vi.spyOn(console, "log").mockImplementation(() => {});
  vi.spyOn(console, "error").mockImplementation(() => {});
});

afterEach(() => {
  for (const store of stores.splice(0)) store.destroy();
  vi.unstubAllGlobals();
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.clearAllMocks();
});

const entry = (id: string, minutesAgo: number, sgv = 120) => ({
  _id: id,
  type: "sgv",
  sgv,
  mills: NOW - minutesAgo * MINUTE,
});
const values = (store: RealtimeStore) => store.entries.map(({ _id, sgv }) => [_id, sgv]);

describe("the glucose a page shows of the bridge's events", () => {
  it("holds a created reading, and one a dataUpdate brings", async () => {
    const store = await openPage();

    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    socket.receive("dataUpdate", [entry("b", 5, 130)]);
    await settle();

    expect(values(store)).toEqual([
      ["b", 130],
      ["a", 120],
    ]);
  });

  it("replaces an updated reading, and adds one whose create it did not hear", async () => {
    const store = await openPage();
    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    await settle();

    socket.receive("update", { colName: "entries", doc: entry("a", 10, 60) });
    socket.receive("update", { colName: "entries", doc: entry("b", 5, 70) });
    await settle();

    expect(values(store)).toEqual([
      ["b", 70],
      ["a", 60],
    ]);
  });

  it("drops a deleted reading, also one deleted right after its create", async () => {
    const store = await openPage();
    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    await settle();

    socket.receive("delete", { colName: "entries", identifier: "a", doc: entry("a", 10) });
    socket.receive("create", { colName: "entries", doc: entry("b", 5) });
    socket.receive("delete", { colName: "entries", identifier: "b", doc: entry("b", 5) });
    await settle();

    expect(values(store)).toEqual([]);
  });
});

describe("the current reading", () => {
  it("is the newest one, and its age grows while no other comes", async () => {
    const store = await openPage();
    expect(store.currentBG).toBe(0);

    socket.receive("create", { colName: "entries", doc: entry("a", 1, 65) });
    await settle();
    expect(store.currentBG).toBe(65);
    const age = store.timeSinceReading;
    await vi.advanceTimersByTimeAsync(4 * MINUTE);

    expect(store.timeSinceReading).not.toBe(age);
    expect(store.timeSinceReading).toContain("5");
  });
});

describe("a page that only listens", () => {
  const random = (seed: number) => () => {
    seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
  };

  it.each(Array.from({ length: 12 }, (_, seed) => seed))(
    "ends with the rows a page opened now reads, through lost connections (sequence %i)",
    async (seed) => {
      const next = random(seed);
      const pick = (below: number) => Math.floor(next() * below);
      let made = 0;
      const send = (event: string, payload: unknown) => {
        if (socket.connected) socket.receive(event, payload);
      };
      const legacy = ({ id, mgdl, mills, legacyApiId }: SensorGlucose) => ({
        colName: "entries",
        doc: { _id: legacyApiId, recordId: id, type: "sgv", sgv: mgdl, mills },
      });
      const native = (doc: Bolus) => ({ colName: "care", recordType: "bolus", doc });
      const store = await openPage();

      for (let step = 0; step < 80; step++) {
        const mills = Date.now() - pick(90) * MINUTE;
        const id = `0198c2a4-${String(++made).padStart(4, "0")}`;
        // No two readings share a value, since two of one time and value are one reading.
        const reading = served.readings.at(pick(served.readings.length));
        const bolus = served.boluses.at(pick(served.boluses.length));
        const move = pick(12);
        if (move < 4) {
          const added = { id, legacyApiId: `u${1000 - made}`, mgdl: 40 + made, mills };
          served.readings.push(added);
          send("create", legacy(added));
          send("dataUpdate", [legacy(added).doc]);
        } else if (move < 6) {
          const added = { id, insulin: made, mills };
          served.boluses.push(added);
          send("create", native({ ...added }));
        } else if (move === 6 && reading) {
          Object.assign(reading, { mgdl: 400 + made, mills });
          send("update", legacy(reading));
        } else if (move === 7 && bolus) {
          Object.assign(bolus, { insulin: made, mills });
          send("update", native({ ...bolus }));
        } else if (move === 8 && reading) {
          served.readings.splice(served.readings.indexOf(reading), 1);
          send("delete", legacy(reading));
        } else if (move === 9 && bolus) {
          served.boluses.splice(served.boluses.indexOf(bolus), 1);
          send("delete", { colName: "care", recordType: "bolus", id: bolus.id });
        } else if (move === 10) {
          if (socket.connected) socket.drop();
          else socket.connect();
        }
        await vi.advanceTimersByTimeAsync(pick(3) * 700);
      }
      if (!socket.connected) socket.connect();
      await settle();

      const rows = (of: RealtimeStore) => ({
        readings: of.entries.map(({ _id, mills, sgv }) => [_id, mills, sgv]),
        boluses: of.boluses.map(({ id, mills, insulin }) => [id, mills, insulin]),
      });
      const listened = rows(store);
      expect(listened).toEqual(rows(await openPage()));
      expect(listened.readings).toHaveLength(served.readings.length);
      expect(listened.boluses).toHaveLength(served.boluses.length);
    }
  );
});

describe("what else a page does with the bridge's events", () => {
  it.each(["create", "update", "delete"])(
    "redraws the treatments of the charts after a treatment %s, not after a reading's",
    async (event) => {
      const store = await openPage();
      const before = store.treatmentRevision;

      socket.receive(event, { colName: "entries", doc: entry("a", 10) });
      expect(store.treatmentRevision).toBe(before);
      socket.receive(event, { colName: "treatments", doc: { _id: "t1" } });

      expect(store.treatmentRevision).toBe(before + 1);
    }
  );

  it.each([
    ["alarm", { level: 1, title: "High", message: "250 mg/dL" }, "warn", "warning"],
    ["urgent_alarm", { level: 2, title: "Urgent low", message: "50 mg/dL" }, "urgent", "error"],
  ] as const)("raises an %s on the screen", async (event, payload, level, kind) => {
    await openPage();

    socket.receive(event, { ...payload, key: "k1", plugin: "simplealarms" });

    const { title, message } = payload;
    expect(alarm.trigger).toHaveBeenCalledExactlyOnceWith(
      expect.objectContaining({ level, title, message, key: "k1", plugin: "simplealarms" })
    );
    expect(toast[kind]).toHaveBeenCalledExactlyOnceWith(
      message,
      expect.objectContaining({ description: title })
    );
  });

  it("clears the alarm on the screen", async () => {
    await openPage();

    socket.receive("clear_alarm", { clear: true });

    expect(alarm.clear).toHaveBeenCalledOnce();
  });

  it.each([
    [0, "info"],
    [1, "warning"],
  ] as const)("shows an announcement of level %i as %s", async (level, kind) => {
    await openPage();

    socket.receive("announcement", { level, title: "Caregiver", message: "Lunch at noon" });

    expect(toast[kind]).toHaveBeenCalledExactlyOnceWith("Lunch at noon", {
      description: "Caregiver",
    });
  });

  it("lists a started tracker once, and one of a definition created meanwhile", async () => {
    served.definitions = [{ id: "d1", name: "Sensor" }];
    const store = await openPage();
    const run = { id: "t1", definitionId: "d1", definitionName: "Sensor", isActive: true };

    socket.receive("trackerUpdate", { action: "create", instance: run });
    socket.receive("trackerUpdate", { action: "create", instance: run });
    expect(store.trackerInstances.map(({ id }: TrackerInstanceDto) => id)).toEqual(["t1"]);
    expect(store.trackerDefinitions).toEqual(served.definitions);

    served.definitions = [...served.definitions, { id: "d2", name: "Site" }];
    served.instances = [run, { id: "t2", definitionId: "d2" }];
    socket.receive("trackerDefinitionUpdate", { definitionId: "d2" });
    await settle();

    expect(store.trackerDefinitions).toEqual(served.definitions);
    expect(store.trackerInstances).toEqual(served.instances);

    const active = store.trackerActiveRevision;
    socket.receive("trackerUpdate", { action: "complete", instance: { ...run, isActive: false } });
    expect(store.trackerInstances).toEqual([served.instances[1]]);
    expect(store.trackerActiveRevision).toBeGreaterThan(active);
  });

  it("lists a pushed notification once, takes its update, and drops it once archived", async () => {
    const store = await openPage();
    const notice = { id: "n1", title: "Low", shownInBell: true, raisedOnDevice: false };

    socket.receive("notificationCreated", notice);
    socket.receive("notificationCreated", notice);
    expect(store.inAppNotifications).toEqual([notice]);
    socket.receive("notificationUpdated", { ...notice, title: "Low, read" });
    expect(store.inAppNotifications).toMatchObject([{ id: "n1", title: "Low, read" }]);
    socket.receive("notificationArchived", { notification: notice, archiveReason: "Dismissed" });
    expect(store.inAppNotifications).toEqual([]);
    expect(closed).toHaveBeenCalledExactlyOnceWith(notice);
  });

  it("lists an update of a notification it does not hold beside the one it holds", async () => {
    const store = await openPage();
    const notice = (id: string) => ({ id, shownInBell: true, raisedOnDevice: false });
    socket.receive("notificationCreated", notice("n1"));

    socket.receive("notificationUpdated", notice("n2"));

    expect(store.inAppNotifications.map(({ id }) => id)).toEqual(["n2", "n1"]);
  });

  it("follows the progress of a connector's sync", async () => {
    const store = await openPage();

    socket.receive("syncProgress", { connectorId: "dexcom", phase: "Syncing" });

    expect(store.syncProgressByConnector.dexcom).toMatchObject({ phase: "Syncing" });
  });
});

describe("a page whose socket went silent", () => {
  /** A reading no event told of, which only a read can bring. */
  const missed = () =>
    served.readings.push({ id: "r1", legacyApiId: "a", mgdl: 90, mills: Date.now() - MINUTE });

  it("reads what it missed while it stays in view, once nothing came for five minutes", async () => {
    const store = await openPage();
    missed();
    await vi.advanceTimersByTimeAsync(4 * MINUTE);
    expect(store.entries).toEqual([]);

    await vi.advanceTimersByTimeAsync(3 * MINUTE);

    expect(values(store)).toEqual([["a", 90]]);
    expect(toast.success).toHaveBeenCalledExactlyOnceWith("Synced 1 missed data points");
  });

  it.each([
    ["comes back into view", () => fire(page, "visibilitychange"), 1],
    ["gets the focus after more than five minutes", () => fire(win, "focus"), 6],
  ])("reads what it missed when it %s", async (_case, back, minutes) => {
    const store = await openPage();
    page.visibilityState = "hidden";
    vi.setSystemTime(Date.now() + minutes * MINUTE);
    missed();
    page.visibilityState = "visible";

    back();
    await vi.advanceTimersByTimeAsync(100);

    expect(values(store)).toEqual([["a", 90]]);
  });

  it("reads again on its own, while in view, what a failed read missed", async () => {
    const store = await openPage();
    missed();
    served.offline = true;
    socket.drop();
    socket.connect();
    await settle();
    expect(store.readFailed("glucose")).toBe(true);

    served.offline = false;
    await vi.advanceTimersByTimeAsync(MINUTE);

    expect(values(store)).toEqual([["a", 90]]);
    expect(store.readFailed("glucose")).toBe(false);
  });

  it("does not bring back a reading deleted while the socket was down", async () => {
    const store = await openPage();
    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    await settle();
    socket.drop();
    socket.connect();
    await settle();
    expect(store.entries).toEqual([]);

    socket.receive("create", { colName: "entries", doc: entry("b", 5) });
    await settle();

    expect(values(store)).toEqual([["b", 120]]);
  });

  it("opens a new socket when the reader asks to reconnect, and closes the old one", async () => {
    const store = await openPage();
    const old = socket;

    store.reconnect();
    await vi.advanceTimersByTimeAsync(2_000);

    expect(old.connected).toBe(false);
    expect(socket).not.toBe(old);
    expect(store.isConnected).toBe(true);
  });

  it("shows that the connection is gone", async () => {
    const store = await openPage();

    socket.drop();

    expect(store.isConnected).toBe(false);
  });
});

describe("a page on a share host", () => {
  const upload = (id: string) =>
    served.readings.push({ id, legacyApiId: id, mgdl: 90, mills: Date.now() });
  const ids = (page: RealtimeStore) => page.entries.map(({ _id }) => _id);

  it("reads its lists each minute from when it opened, with no notice, socket or ticket", async () => {
    const shared = await openPage({ shareHost: true });
    const held: string[] = [];

    for (let minute = 1; minute <= 7; minute++) {
      const id = `r${minute}`;
      upload(id);
      const before = served.reads;
      await vi.advanceTimersByTimeAsync(MINUTE);
      held.unshift(id);
      expect(ids(shared)).toEqual(held);
      // The glucose and the boluses, once each.
      expect(served.reads - before).toBe(2);
    }

    expect(toast.success).not.toHaveBeenCalled();
    expect(opened).not.toHaveBeenCalled();
    expect(fetch).not.toHaveBeenCalled();
  });

  it.each([
    ["comes back into view", () => fire(page, "visibilitychange"), 1],
    ["comes back into view after a long time", () => fire(page, "visibilitychange"), 6],
    ["gets the focus after more than five minutes", () => fire(win, "focus"), 6],
  ])("reads at once and shows no notice when it %s", async (_case, back, minutes) => {
    const shared = await openPage({ shareHost: true });
    page.visibilityState = "hidden";
    vi.setSystemTime(Date.now() + minutes * MINUTE);
    upload("a");
    page.visibilityState = "visible";

    back();
    await vi.advanceTimersByTimeAsync(100);

    expect(ids(shared)).toEqual(["a"]);
    expect(toast.success).not.toHaveBeenCalled();
  });

  it("reads in the background while hidden, with no notice", async () => {
    const shared = await openPage({ shareHost: true });
    page.visibilityState = "hidden";
    fire(page, "visibilitychange");
    upload("a");

    await vi.advanceTimersByTimeAsync(MINUTE);

    expect(ids(shared)).toEqual(["a"]);
    expect(toast.success).not.toHaveBeenCalled();
  });
});

describe("the treatments behind a marker of the chart", () => {
  const at = { mills: NOW - 10 * MINUTE };

  it("are the one the marker names and those of the same meal", async () => {
    const store = await openPage();
    const meal = { id: "b1", correlationId: "meal", ...at } as Bolus;
    const carbs = { id: "c1", correlationId: "meal", ...at } as CarbIntake;
    store.boluses = [{ id: "b0", correlationId: "other", ...at } as Bolus, meal];
    store.carbIntakes = [{ id: "c0", ...at } as CarbIntake, carbs];

    expect(store.findEntryById("b1")).toEqual({ kind: "bolus", data: meal });
    expect(store.findEntryById("c1")).toEqual({ kind: "carbs", data: carbs });
    expect(store.findEntryById("none")).toBeUndefined();
    expect(store.findCorrelatedEntries({ kind: "bolus", data: meal })).toEqual([
      { kind: "carbs", data: carbs },
    ]);
    expect(store.findCorrelatedEntries({ kind: "carbs", data: store.carbIntakes[0] })).toEqual([]);
  });

  it("are the whole meal by whichever part is opened, its long-acting injection too", async () => {
    const store = await openPage();
    store.boluses = [{ id: "b1", correlationId: "meal", ...at } as Bolus];
    store.carbIntakes = [{ id: "c1", correlationId: "meal", ...at } as CarbIntake];
    store.basalInjections = [
      { id: "i0", correlationId: "other", ...at } as BasalInjection,
      { id: "i1", correlationId: "meal", ...at } as BasalInjection,
    ];
    const partsWith = (id: string) => {
      const entry = store.findEntryById(id)!;
      return [entry, ...store.findCorrelatedEntries(entry)].map(({ kind, data }) => [
        kind,
        data.id,
      ]);
    };
    const [bolus, carbs, injection] = [
      ["bolus", "b1"],
      ["carbs", "c1"],
      ["basalInjection", "i1"],
    ];

    expect(partsWith("b1")).toEqual([bolus, carbs, injection]);
    expect(partsWith("c1")).toEqual([carbs, bolus, injection]);
    expect(partsWith("i1")).toEqual([injection, bolus, carbs]);
  });

  it("are held as a whole only for a day, and only while every list is read", async () => {
    const store = await openPage();
    const bolus = (minutesAgo: number, correlationId?: string) =>
      ({
        kind: "bolus",
        data: { id: "b1", correlationId, mills: NOW - minutesAgo * MINUTE },
      }) as const;

    expect(store.holdsGroupOf(bolus(10, "meal"))).toBe(true);
    expect(store.holdsGroupOf(bolus(25 * 60, "meal"))).toBe(false);
    expect(store.holdsGroupOf(bolus(25 * 60))).toBe(true);

    setListRead(store, "basalInjections", "failed", { fromMs: 0, toMs: NOW - 10 * MINUTE });
    expect(store.holdsGroupOf(bolus(10, "meal"))).toBe(false);
    expect(store.holdsGroupOf(bolus(9, "meal"))).toBe(true);

    setListRead(store, "basalInjections", "loaded");
    store.readsLiveData = () => true;
    store.isReady = false;
    expect(store.holdsGroupOf(bolus(10, "meal"))).toBe(false);
  });

  it("are listed as recent for a day", async () => {
    const store = await openPage();
    store.boluses = [
      { id: "b1", mills: NOW - 23 * 60 * MINUTE } as Bolus,
      { id: "b2", mills: NOW - 25 * 60 * MINUTE } as Bolus,
    ];
    store.basalInjections = [
      { id: "i1", mills: NOW - 22 * 60 * MINUTE } as BasalInjection,
      { id: "i2", mills: NOW - 26 * 60 * MINUTE } as BasalInjection,
    ];

    expect(store.recentEntries.map(({ data }) => data.id)).toEqual(["i1", "b1"]);
  });
});

describe("a page that is closed", () => {
  it("hears the bridge again when it is opened again", async () => {
    const store = await openPage();
    store.stop();

    const opening = store.initialize();
    await vi.advanceTimersByTimeAsync(1_000);
    await opening;
    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    await settle();

    expect(values(store)).toEqual([["a", 120]]);
  });

  it("closes its socket and leaves no timer, listener or read behind", async () => {
    const store = await openPage();
    page.visibilityState = "hidden";
    fire(page, "visibilitychange");
    socket.receive("create", { colName: "entries", doc: entry("a", 10) });
    socket.receive("create", { colName: "devicestatus", doc: { _id: "d1", pump: {} } });
    socket.drop();
    socket.connected = true;

    store.destroy();
    expect(vi.getTimerCount()).toBe(0);
    const { reads } = served;
    await vi.advanceTimersByTimeAsync(20 * MINUTE);

    expect(socket.connected).toBe(false);
    expect(served.reads).toBe(reads);
    expect(store.entries).toEqual([]);
    expect(page.removeEventListener.mock.calls).toEqual(page.addEventListener.mock.calls);
    expect(win.removeEventListener.mock.calls).toEqual(win.addEventListener.mock.calls);
  });
  it("leaves no notice, read or refresh pending when closed in view after a failed read", async () => {
    const store = await openPage();
    socket.receive("create", { colName: "devicestatus", doc: { _id: "d1", pump: {} } });
    served.offline = true;
    socket.drop();
    socket.connect();
    await settle();
    socket.drop();
    expect(vi.getTimerCount()).toBeGreaterThan(0);

    store.destroy();

    expect(vi.getTimerCount()).toBe(0);
  });
});
