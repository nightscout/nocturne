import { render } from "vitest-browser-svelte";
import { describe, it, expect, vi, afterEach } from "vitest";
import { flushSync } from "svelte";
import Harness from "./realtime-store-harness.svelte";
import { RealtimeStore } from "./realtime-store.svelte";

describe("createRealtimeStore singleton lifecycle", () => {
  it("returns the same singleton across mounts until destroy(), then a fresh one", async () => {
    let first!: RealtimeStore;
    await render(Harness, { props: { onstore: (s: RealtimeStore) => (first = s) } });

    // A second mount reuses the module-level singleton.
    let cached!: RealtimeStore;
    await render(Harness, { props: { onstore: (s: RealtimeStore) => (cached = s) } });
    expect(cached).toBe(first);

    // Tearing the store down must clear the singleton so a later mount
    // (e.g. re-entering the authenticated layout) starts from clean state
    // rather than inheriting stale realtime data.
    first.destroy();

    let afterDestroy!: RealtimeStore;
    await render(Harness, {
      props: { onstore: (s: RealtimeStore) => (afterDestroy = s) },
    });
    expect(afterDestroy).not.toBe(first);
  });
});

describe("RealtimeStore currentEntry", () => {
  it("stays the same object when an older entry arrives beside the document's reading", () => {
    const store = new RealtimeStore({
      url: "",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const newest = { _id: "a", type: "sgv", mills: 2000, sgv: 104 };
    store.firstReading = { type: "sgv", mills: 2000, sgv: 104, served: { delta: -3 } };
    store.entries = [newest];
    const seen: unknown[] = [];
    const cleanup = $effect.root(() => {
      $effect(() => {
        seen.push(store.currentEntry);
      });
    });
    flushSync();

    store.entries = [newest, { _id: "b", type: "sgv", mills: 1000, sgv: 90 }];
    flushSync();

    expect(seen).toEqual([{ ...newest, served: { delta: -3 } }]);
    cleanup();
  });

  it("is the reading the server holds, over a newer one of another CGM, until it lets go", () => {
    const store = new RealtimeStore({
      url: "",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const primary = { _id: "a", type: "sgv", mills: 1000, sgv: 66, direction: "Flat" };
    const other = { _id: "b", type: "sgv", mills: 2000, sgv: 84 };
    const held = { type: "sgv", mills: 1000, sgv: 66, served: {}, heldUntil: store.now + 60_000 };
    store.entries = [other];
    store.heldReading = held;
    expect(store.currentEntry).toEqual(held);

    store.entries = [other, primary];
    expect(store.currentEntry).toEqual(primary);
    expect(store.currentBG).toBe(66);
    expect(store.newestReadings).toBe("2000:84,1000:66");

    const hiddenCopy = { ...held, mills: 2500 };
    store.heldReading = hiddenCopy;
    expect(store.currentEntry).toEqual(hiddenCopy);

    store.now = held.heldUntil + 1;
    expect(store.currentEntry).toEqual(other);
  });
});

describe("RealtimeStore recentEntries", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("lists nothing older than 24 hours in a page that stays open", () => {
    vi.useFakeTimers();
    const start = Date.parse("2026-01-01T12:00:00Z");
    vi.setSystemTime(start);
    const store = new RealtimeStore({
      url: "",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const hour = 3_600_000;
    const records = (kind: string) => [
      { id: `${kind} at 14:00`, mills: start + 2 * hour },
      { id: `${kind} at 11:00`, mills: start - hour },
    ];
    store.boluses = records("bolus").map((record) => ({ ...record, insulin: 1 }));
    store.carbIntakes = records("carbs").map((record) => ({ ...record, carbs: 20 }));
    const listed = () => store.recentEntries.map((entry) => entry.data.id).sort();
    expect(listed()).toEqual([
      "bolus at 11:00",
      "bolus at 14:00",
      "carbs at 11:00",
      "carbs at 14:00",
    ]);

    vi.setSystemTime(start + 24 * hour);
    store.now = Date.now();
    flushSync();

    expect(listed()).toEqual(["bolus at 14:00", "carbs at 14:00"]);
    store.destroy();
  });

  it("recomputes once a minute, not on every clock tick", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-01-01T12:00:10Z"));
    const store = new RealtimeStore({
      url: "",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const seen: unknown[] = [];
    const cleanup = $effect.root(() => {
      $effect(() => {
        seen.push(store.recentEntries);
      });
    });
    flushSync();

    for (const at of ["12:00:20", "12:00:40", "12:00:59"]) {
      vi.setSystemTime(new Date(`2026-01-01T${at}Z`));
      store.now = Date.now();
      flushSync();
    }
    expect(seen).toHaveLength(1);

    vi.setSystemTime(new Date("2026-01-01T12:01:01Z"));
    store.now = Date.now();
    flushSync();
    expect(seen).toHaveLength(2);

    cleanup();
    store.destroy();
  });
});

describe("RealtimeStore restart", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("runs again when initialised after destroy(), as when a withdrawn grant is restored", async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-01-01T12:00:00Z"));
    const store = new RealtimeStore({
      url: "",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });

    await store.initialize();
    store.destroy();
    vi.setSystemTime(new Date("2026-01-01T12:05:00Z"));
    store.now = 0;
    vi.advanceTimersByTime(3000);
    expect(store.now).toBe(0);

    await store.initialize();
    vi.advanceTimersByTime(1000);

    expect(store.now).toBe(Date.now());
    store.destroy();
  });
});
