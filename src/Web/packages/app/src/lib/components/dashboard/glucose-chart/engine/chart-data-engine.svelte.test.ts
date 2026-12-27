import {
  deferredQuery,
  pendingQuery,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { MissingTherapySetting } from "@nocturne/api-client";

vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: vi.fn(() => remoteQuery(() => served)),
}));
// The store registers its handlers on the client; capturing them lets a test deliver a
// socket event the way the bridge would.
const socketHandlers = vi.hoisted(() => ({}) as Record<string, (event: unknown) => void>);
vi.mock("#lib/websocket/websocket-client.svelte.js", () => ({
  WebSocketClient: class {
    on(event: string, handler: (event: unknown) => void) {
      socketHandlers[event] = handler;
    }
    connect() {}
    ensureConnected() {}
    disconnect() {}
  },
}));
// A query double: awaiting it answers with what it last fetched, as a cached SvelteKit
// query does, and only `refresh` asks the server again.
const forecast = vi.hoisted(() => ({ fetches: 0 }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => {
    if (forecast.fetches === 0) forecast.fetches = 1;
    return remoteQuery(() => (forecast.fetches > 0 ? { eventualBg: forecast.fetches } : null), {
      refresh: () => {
        forecast.fetches++;
      },
    });
  }),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { error } from "@sveltejs/kit";
import { flushSync } from "svelte";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { getChartData } from "#lib/api/chart-data.remote.js";
import { getPredictions, getPredictionStatus } from "#lib/api/predictions.remote.js";
import { GLUCOSE_NEUTRAL_COLOR, transformChartData } from "@nocturne/charts/core";
import { setListRead } from "#lib/test-stubs/test-realtime-store.js";
import type { Entry } from "#lib/websocket/types.js";
import Harness from "./chart-data-engine-harness.test.svelte";
import type { ChartDataView } from "@nocturne/charts";
import type { ChartDataEngineOptions } from "./chart-data-engine.svelte";
import type { ChartRead } from "#lib/utils/chart-read.js";

// The server half of the merge is deliberately empty, so every point the engine
// produces came from the realtime store and the window under test is the only
// thing deciding which ones survive.
const served = {
  ...transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0 }),
  readAt: 0,
};

const MINUTE = 60 * 1000;
const HOUR = 60 * MINUTE;

function reading(minutesAgo: number, sgv: number): Entry {
  return {
    _id: `e-${minutesAgo}`,
    type: "sgv",
    mills: Date.now() - minutesAgo * MINUTE,
    sgv,
  };
}

/**
 * The realtime store holds the last 1000 readings — several days' worth — so what bounds the merge
 * decides how much of that a chart is handed.
 */
const entries = [reading(10, 110), reading(120, 120), reading(6 * 60, 130), reading(30 * 60, 140)];

async function glucoseOf(options: ChartDataEngineOptions) {
  let engine!: ChartDataView;
  await render(Harness, {
    props: {
      entries,
      options,
      onengine: (e: ChartDataView) => (engine = e),
    },
  });

  // The engine fetches its server half in an effect; nothing merges until it lands.
  await vi.waitFor(() => expect(engine.serverChartData).not.toBeNull());
  return engine.glucoseData.map((p) => p.sgv).sort((a, b) => a - b);
}

describe("chart data engine — realtime merge window", () => {
  it("reaches no further than a display-window consumer draws", async () => {
    // The sidebar sparkline renders `displayDateRange` and nothing wider, so
    // readings outside it are points it would never draw.
    const sgvs = await glucoseOf({
      focusHours: 3,
      enablePredictions: false,
      dataWindow: "display",
    });

    expect(sgvs).toEqual([110, 120]);
  });

  it("keeps the full buffer by default", async () => {
    // Anything that renders `fullXDomain` — GlucoseChartCard's mini overview —
    // draws 48 hours whether or not it was handed them up front, so a consumer
    // that says nothing must keep the wide merge.
    const sgvs = await glucoseOf({ focusHours: 3, enablePredictions: false });

    expect(sgvs).toEqual([110, 120, 130, 140]);
  });

  describe("whose page gives its read", () => {
    const dateRange = { from: new Date(7 * MINUTE), to: new Date(HOUR + 1) };

    async function engineReading(query: ReturnType<typeof remoteQuery<typeof served>>) {
      vi.mocked(getChartData).mockClear();
      const readChartData = vi.fn(() => query);
      let engine!: ChartDataView;
      await render(Harness, {
        props: {
          entries,
          options: { dateRange, enablePredictions: false, readChartData },
          onengine: (e: ChartDataView) => (engine = e),
        },
      });
      return { engine, readChartData };
    }

    it("reads its window through it", async () => {
      const { engine, readChartData } = await engineReading(remoteQuery(() => served));

      await vi.waitFor(() => expect(engine.serverChartData).toEqual(served));
      expect(readChartData).toHaveBeenCalledExactlyOnceWith({
        startTime: 5 * MINUTE,
        endTime: 65 * MINUTE,
        intervalMinutes: 5,
      });
      expect(getChartData).not.toHaveBeenCalled();
    });

    it("draws what a refresh of it brings", async () => {
      let answer = served;
      const query = remoteQuery(() => answer, {
        refresh: () => {
          answer = { ...served, maxIob: 7 };
        },
      });
      const { engine } = await engineReading(query);
      await vi.waitFor(() => expect(engine.serverChartData?.maxIob).toBe(0));

      await query.refresh();

      await vi.waitFor(() => expect(engine.serverChartData?.maxIob).toBe(7));
    });

    it("says why it could not be read", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      const { engine } = await engineReading(remoteQueryError(new Error("down")));

      await vi.waitFor(() => expect(engine.chartDataError).not.toBeNull());
      expect(engine.serverChartData).toBeNull();
    });
  });

  it("includes a reading sitting exactly on either bound", async () => {
    // The bounds are the caller's own instants here, so both comparisons can be
    // pinned without depending on where the minute happens to have ticked.
    const from = Date.now() - 5 * HOUR;
    const to = Date.now() - 1 * HOUR;

    let engine!: ChartDataView;
    await render(Harness, {
      props: {
        entries: [
          { _id: "before", type: "sgv", mills: from - 1, sgv: 60 },
          { _id: "on-from", type: "sgv", mills: from, sgv: 70 },
          { _id: "on-to", type: "sgv", mills: to, sgv: 80 },
          { _id: "after", type: "sgv", mills: to + 1, sgv: 90 },
        ],
        options: {
          enablePredictions: false,
          dateRange: { from: new Date(from), to: new Date(to) },
        },
        onengine: (e: ChartDataView) => (engine = e),
      },
    });
    await vi.waitFor(() => expect(engine.serverChartData).not.toBeNull());

    expect(engine.glucoseData.map((p) => p.sgv).sort((a, b) => a - b)).toEqual([70, 80]);
  });
});

describe("chart data engine — realtime glucose source", () => {
  const sidebar: ChartDataEngineOptions = {
    focusHours: 3,
    enablePredictions: false,
    dataWindow: "display",
    glucoseSource: "realtime",
  };

  async function mountSidebar(
    options: ChartDataEngineOptions = sidebar,
    onstore?: (store: RealtimeStore) => void
  ) {
    let engine!: ChartDataView;
    vi.mocked(getChartData).mockClear();
    await render(Harness, {
      props: {
        entries,
        options,
        onengine: (e: ChartDataView) => (engine = e),
        onstore,
      },
    });
    return engine;
  }

  it("draws the display window from the store's readings without asking the server", async () => {
    const engine = await mountSidebar();
    await new Promise((r) => setTimeout(r, 50));

    expect(getChartData).not.toHaveBeenCalled();
    expect(engine.serverChartData).toBeNull();
    expect(engine.glucoseData.map((p) => p.sgv).sort((a, b) => a - b)).toEqual([110, 120]);
  });

  const colours = (engine: ChartDataView) => [...new Set(engine.glucoseData.map((p) => p.color))];

  it("knows no thresholds and colours no reading while the therapy state is still to load", async () => {
    const engine = await mountSidebar();

    expect(engine.thresholds).toBeNull();
    expect(engine.glucoseData.length).toBeGreaterThan(1);
    expect(colours(engine)).toEqual([GLUCOSE_NEUTRAL_COLOR]);
  });

  it("knows none after the first load failed, takes the person's own when a later one lands, and keeps them when a re-read fails", async () => {
    let store!: RealtimeStore;
    const engine = await mountSidebar(sidebar, (s) => {
      store = s;
      setListRead(s, "therapyState", "failed");
    });
    expect(store.readFailed("therapyState")).toBe(true);
    expect(engine.thresholds).toBeNull();
    expect(colours(engine)).toEqual([GLUCOSE_NEUTRAL_COLOR]);

    const own = { veryLow: 60, low: 115, high: 160, veryHigh: 220 };
    store.chartThresholds = own;
    setListRead(store, "therapyState", "loaded");
    flushSync();
    expect(engine.thresholds).toMatchObject(own);
    const landed = colours(engine);
    expect(landed.sort()).toEqual(["var(--glucose-in-range)", "var(--glucose-low)"]);

    setListRead(store, "therapyState", "failed");
    flushSync();
    expect(engine.thresholds).toMatchObject(own);
    expect(colours(engine).sort()).toEqual(landed);
  });

  it("uses the shared cut for one the server sent as 0", async () => {
    const engine = await mountSidebar(sidebar, (s) => {
      s.chartThresholds = { veryLow: 0, low: 0, high: 115, veryHigh: 0 };
    });

    expect(engine.thresholds).toMatchObject({ veryLow: 54, low: 70, high: 115, veryHigh: 250 });
  });

  it("takes the thresholds the store holds, colouring points by them", async () => {
    const engine = await mountSidebar(sidebar, (s) => {
      s.chartThresholds = {
        veryLow: 54,
        low: 70,
        high: 115,
        veryHigh: 250,
        targetLow: 90,
        targetHigh: 110,
      };
    });

    expect(engine.thresholds).toMatchObject({ high: 115, targetLow: 90, targetHigh: 110 });
    const colourOf = (sgv: number) => engine.glucoseData.find((p) => p.sgv === sgv)?.color;
    expect(colourOf(110)).toBe("var(--glucose-in-range)");
    expect(colourOf(120)).toBe("var(--glucose-high)");
  });

  it("sizes the axis to the readings in its window with no therapy state, rising and falling with them", async () => {
    let store!: RealtimeStore;
    const engine = await mountSidebar(sidebar, (s) => {
      store = s;
    });

    const axisMax = () => engine.glucoseAxisMaxOver(engine.displayDateRange);

    expect(axisMax()).toBeCloseTo(250 * 1.05);

    store.entries = [reading(5, 400), ...store.entries];
    flushSync();
    expect(axisMax()).toBeCloseTo(400 * 1.05);

    store.entries = store.entries.filter((e) => e.sgv !== 400);
    flushSync();
    expect(axisMax()).toBeCloseTo(250 * 1.05);
  });

  it("breaks the line over a gap a missed read left, until a read covers it", async () => {
    let store!: RealtimeStore;
    const engine = await mountSidebar(sidebar, (s) => {
      store = s;
      setListRead(s, "glucose", "failed", {
        fromMs: Date.now() - 2 * HOUR,
        toMs: Date.now() - 15 * MINUTE,
      });
    });
    const runStarts = () => engine.glucoseData.filter((p) => p.startsRun).map((p) => p.sgv);

    expect(runStarts()).toEqual([110]);

    setListRead(store, "glucose", "loaded");
    flushSync();
    expect(runStarts()).toEqual([]);
  });

  it("makes no remote call at all", async () => {
    vi.mocked(getPredictionStatus).mockClear();
    await mountSidebar();
    await new Promise((r) => setTimeout(r, 50));

    expect(getChartData).not.toHaveBeenCalled();
    expect(getPredictionStatus).not.toHaveBeenCalled();
  });

  it("checks prediction status when predictions are enabled", async () => {
    vi.mocked(getPredictionStatus).mockClear();
    await mountSidebar({ focusHours: 3 });

    await vi.waitFor(() => expect(getPredictionStatus).toHaveBeenCalledTimes(1));
  });

  it("does not refresh recent data when treatment data changes or the fallback timer fires", async () => {
    vi.useFakeTimers();
    try {
      let store!: RealtimeStore;
      await mountSidebar(
        {
          ...sidebar,
          initialChartData: {
            ...transformChartData({
              maxBasalRate: 0,
              maxIob: 0,
              minIob: 0,
              maxCob: 0,
            }),
            readAt: 0,
          },
        },
        (s) => {
          store = s;
          s.isReady = true;
        }
      );
      await vi.advanceTimersByTimeAsync(0);
      store.boluses = [{ id: "new" }];
      await vi.advanceTimersByTimeAsync(6 * MINUTE);

      expect(getChartData).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it("still asks the server by default", async () => {
    await mountSidebar({ focusHours: 3, enablePredictions: false });

    await vi.waitFor(() => expect(getChartData).toHaveBeenCalledTimes(1));
  });
});

describe("chart data engine — predictions", () => {
  afterEach(() => {
    vi.mocked(getPredictionStatus).mockImplementation((() =>
      remoteQuery(() => ({ available: false }))) as never);
  });

  it("asks for predictions while the service status is still unknown", async () => {
    vi.mocked(getPredictionStatus).mockImplementation((() => pendingQuery()) as never);
    vi.mocked(getPredictions).mockClear();

    await render(Harness, {
      props: {
        entries: [],
        options: {
          focusHours: 3,
          initialChartData: {
            ...transformChartData({
              glucoseData: [{ time: Date.now() - MINUTE, sgv: 120 }],
            } as never),
            readAt: 0,
          },
        },
        onengine: () => {},
      },
    });

    await vi.waitFor(() => expect(getPredictions).toHaveBeenCalledTimes(1));
  });

  it("fetches the forecast afresh when a newer reading arrives", async () => {
    vi.useFakeTimers();
    try {
      vi.mocked(getPredictionStatus).mockImplementation((() => pendingQuery()) as never);
      forecast.fetches = 0;
      const withReading = (minutesAgo: number) => ({
        ...transformChartData({
          glucoseData: [{ time: Date.now() - minutesAgo * MINUTE, sgv: 120 }],
        } as never),
        readAt: Date.now(),
      });
      vi.mocked(getChartData).mockImplementation((() =>
        remoteQuery(() => withReading(1))) as never);

      let engine!: ChartDataView;
      let store!: RealtimeStore;
      await render(Harness, {
        props: {
          entries: [],
          options: { focusHours: 3, initialChartData: withReading(6) },
          onengine: (e: ChartDataView) => (engine = e),
          onstore: (s: RealtimeStore) => {
            store = s;
            s.isReady = false;
            s.deviceStatuses = [];
          },
        },
      });
      await vi.advanceTimersByTimeAsync(0);
      store.isReady = true;
      flushSync();
      await vi.advanceTimersByTimeAsync(0);
      const first = engine.predictionData?.eventualBg;

      store.deviceStatuses = [{ _id: "loop-cycle" }] as never;
      await vi.advanceTimersByTimeAsync(3000);

      expect(first).toBeDefined();
      expect(engine.predictionData?.eventualBg).toBeGreaterThan(first!);
    } finally {
      vi.useRealTimers();
      vi.mocked(getChartData).mockReset();
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => served)) as never);
    }
  });
});

describe("chart data engine: the forecast of the newest reading", () => {
  const start = Date.UTC(2026, 2, 4, 10, 1);
  const answer = (eventualBg: number) => remoteQuery(() => ({ eventualBg }));

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(start);
    vi.mocked(getPredictionStatus).mockImplementation((() => pendingQuery()) as never);
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.mocked(getPredictionStatus).mockImplementation((() =>
      remoteQuery(() => ({ available: false }))) as never);
    vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => served)) as never);
  });

  /** Reads `first` for the window, then `second` for the newer reading that joins it. */
  async function readTwice(first: object, second: object) {
    vi.mocked(getPredictions)
      .mockImplementationOnce((() => first) as never)
      .mockImplementationOnce((() => second) as never);
    const withReadings = (...minutesAgo: number[]) => ({
      ...transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData: minutesAgo.map((minutes) => ({ time: start - minutes * MINUTE, sgv: 120 })),
      }),
      readAt: Date.now(),
    });
    const options = $state<ChartDataEngineOptions>({
      focusHours: 3,
      initialChartData: withReadings(6),
    });
    let engine!: ChartDataView;
    await render(Harness, {
      props: { entries: [], options, onengine: (e: ChartDataView) => (engine = e) },
    });
    await vi.advanceTimersByTimeAsync(0);
    const before = engine.predictionData?.eventualBg;
    options.initialChartData = withReadings(6, 1);
    flushSync();
    await vi.advanceTimersByTimeAsync(0);
    return { engine, before };
  }

  it("is removed, with the reason, when the read for the newer reading fails", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const { engine, before } = await readTwice(answer(150), remoteQueryError(new Error("down")));

    expect(before).toBe(150);
    expect(engine.predictionData).toBeNull();
    expect(engine.predictionError).toBe("Predictions are unavailable right now.");
  });

  it("is not replaced by the answer for an older reading that comes later", async () => {
    const late = deferredQuery<{ eventualBg: number }>();
    const { engine } = await readTwice(late.query, answer(90));

    late.settle({ eventualBg: 150 });
    await vi.advanceTimersByTimeAsync(0);

    expect(engine.predictionData?.eventualBg).toBe(90);
  });
});

describe("chart data engine — refused fetch", () => {
  it("surfaces the API's reason for refusing the range", async () => {
    const detail = "Date range must not exceed 366 days.";
    // What SvelteKit hands a client for a query whose server half threw
    // error(400, detail): an HttpError, not an Error.
    let refused: unknown;
    try {
      error(400, detail);
    } catch (e) {
      refused = e;
    }
    vi.mocked(getChartData).mockReturnValueOnce(remoteQueryError(refused) as never);

    let engine!: ChartDataView;
    await render(Harness, {
      props: {
        entries: [],
        options: { focusHours: 3, enablePredictions: false },
        onengine: (e: ChartDataView) => (engine = e),
      },
    });

    await vi.waitFor(() => expect(engine.chartDataError).toBe(detail));
    expect(engine.serverChartData).toBeNull();
  });

  it("shows its own message for a share-host 401 rather than the status phrase", async () => {
    // The generated query's share-host 401 arm: error(401, 'Unauthorized').
    let refused: unknown;
    try {
      error(401, "Unauthorized");
    } catch (e) {
      refused = e;
    }
    vi.mocked(getChartData).mockReturnValueOnce(remoteQueryError(refused) as never);

    let engine!: ChartDataView;
    await render(Harness, {
      props: {
        entries: [],
        options: { focusHours: 3, enablePredictions: false },
        onengine: (e: ChartDataView) => (engine = e),
      },
    });

    await vi.waitFor(() =>
      expect(engine.chartDataError).toBe("The chart data could not be loaded.")
    );
  });
});

describe("chart data engine: whether its data is loaded", () => {
  it("is not until the store has read its readings, for a chart drawn from the store", async () => {
    let engine!: ChartDataView;
    let store!: RealtimeStore;
    await render(Harness, {
      props: {
        entries: [],
        options: { enablePredictions: false, dataWindow: "display", glucoseSource: "realtime" },
        onengine: (e: ChartDataView) => (engine = e),
        onstore: (s: RealtimeStore) => (store = s),
      },
    });

    expect(engine.dataLoaded).toBe(false);
    store.currentReadingLoaded = true;
    expect(engine.dataLoaded).toBe(true);
  });

  it("is not while its own read is out, whatever the store has loaded", async () => {
    vi.mocked(getChartData).mockReturnValueOnce(pendingQuery() as never);
    let engine!: ChartDataView;
    let store!: RealtimeStore;
    await render(Harness, {
      props: {
        entries,
        options: { focusHours: 3, enablePredictions: false },
        onengine: (e: ChartDataView) => (engine = e),
        onstore: (s: RealtimeStore) => (store = s),
      },
    });
    store.currentReadingLoaded = true;
    await vi.waitFor(() => expect(getChartData).toHaveBeenCalled());

    expect(engine.dataLoaded).toBe(false);
  });
});

describe("chart data engine: refresh of a live window", () => {
  const SECOND = 1000;
  type Served = ChartRead;
  type Store = RealtimeStore;

  const noData = (): Served => ({
    ...transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0 }),
    readAt: Date.now(),
  });

  function boluslike(minutesAgo: number): Served {
    const data = noData();
    data.bolusMarkers = [{ time: new Date(Date.now() - minutesAgo * MINUTE), insulin: 2 }] as never;
    return data;
  }

  async function mount(
    initial: Served = noData(),
    initialLoad?: (s: Store) => void,
    options: ChartDataEngineOptions = {
      focusHours: 3,
      enablePredictions: false,
      initialChartData: initial,
    },
    firstRead?: unknown
  ) {
    if (!vi.isFakeTimers()) vi.useFakeTimers();
    vi.mocked(getChartData).mockReset();
    vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => boluslike(1))) as never);
    if (firstRead) vi.mocked(getChartData).mockImplementationOnce((() => firstRead) as never);
    let engine!: ChartDataView;
    let store!: Store;
    await render(Harness, {
      props: {
        entries: [],
        options,
        onengine: (e: ChartDataView) => (engine = e),
        // The store is a process-wide singleton, so reset what earlier tests left on it
        // before the engine is created.
        onstore: (s: Store) => {
          store = s;
          s.now = Date.now();
          s.isReady = false;
          s.boluses = [];
          s.carbIntakes = [];
          s.bgChecks = [];
          s.deviceEvents = [];
          s.deviceStatuses = [];
        },
      },
    });
    await vi.advanceTimersByTimeAsync(0);
    initialLoad?.(store);
    store.isReady = true;
    flushSync();
    await vi.advanceTimersByTimeAsync(0);
    return { engine, store };
  }

  const insulinOf = (engine: ChartDataView) =>
    engine.serverChartData?.bolusMarkers.map((m) => m.insulin);
  const calls = () => vi.mocked(getChartData).mock.calls.length;
  const spanHours = (call: number) => {
    const { startTime, endTime } = vi.mocked(getChartData).mock.calls[call][0] as {
      startTime: number;
      endTime: number;
    };
    return (endTime - startTime) / HOUR;
  };

  afterEach(() => {
    vi.useRealTimers();
  });

  it("does not fetch on mount, including when the store's initial load lands", async () => {
    await mount(undefined, (s) => {
      s.boluses = [{ id: "loaded" }];
    });
    await vi.advanceTimersByTimeAsync(4 * SECOND);

    expect(calls()).toBe(0);
  });

  it("refetches once the debounce passes after the store's treatment data changes, replacing the window", async () => {
    const initial = noData();
    initial.bolusMarkers = [{ time: new Date(Date.now() - 2 * MINUTE), insulin: 5 }] as never;
    const { engine, store } = await mount(initial);

    store.boluses = [{ id: "new" }];
    await vi.advanceTimersByTimeAsync(1 * SECOND);
    expect(calls()).toBe(0);
    await vi.advanceTimersByTimeAsync(2 * SECOND);

    expect(calls()).toBe(1);
    expect(insulinOf(engine)).toEqual([2]);
  });

  it("coalesces changes inside the debounce into one fetch", async () => {
    const { store } = await mount();

    store.boluses = [{ id: "a" }];
    await vi.advanceTimersByTimeAsync(1 * SECOND);
    store.boluses = [{ id: "a" }, { id: "b" }];
    await vi.advanceTimersByTimeAsync(4 * SECOND);

    expect(calls()).toBe(1);
  });

  it("refreshes on the 5-minute fallback, not on each minute, and re-arms after a data refresh", async () => {
    const { store } = await mount();

    // The harness never starts the store's clock, so tick it by hand as production does.
    for (let minute = 0; minute < 4; minute++) {
      await vi.advanceTimersByTimeAsync(MINUTE);
      store.now = Date.now();
      flushSync();
      expect(calls()).toBe(0);
    }
    await vi.advanceTimersByTimeAsync(MINUTE + SECOND);
    expect(calls()).toBe(1);

    store.boluses = [{ id: "a" }];
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    expect(calls()).toBe(2);
    // The data refresh restarted the timer: 4 minutes later is still not due.
    await vi.advanceTimersByTimeAsync(4 * MINUTE);
    expect(calls()).toBe(2);
    await vi.advanceTimersByTimeAsync(1 * MINUTE);
    expect(calls()).toBe(3);
  });

  it("drops a response that a later refresh has overtaken", async () => {
    const { engine, store } = await mount();
    const slow = deferredQuery<Served>();
    vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);

    store.boluses = [{ id: "a" }];
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    store.boluses = [{ id: "a" }, { id: "b" }];
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    expect(insulinOf(engine)).toEqual([2]);

    slow.settle(noData());
    await vi.advanceTimersByTimeAsync(0);

    expect(engine.serverChartData?.bolusMarkers).toHaveLength(1);
  });

  const pageData = (insulin: number) => {
    const data = noData();
    data.bolusMarkers = [{ time: new Date(Date.now() - MINUTE), insulin }] as never;
    return data;
  };
  const reactiveOptions = (initialChartData: Served | null) => {
    const options = $state<ChartDataEngineOptions>({
      focusHours: 3,
      enablePredictions: false,
      initialChartData,
    });
    return options;
  };

  it("adopts replaced page data as a fresh window", async () => {
    const options = reactiveOptions(noData());
    const { engine } = await mount(undefined, undefined, options);

    // Every successful form submit runs invalidateAll(), which hands the page new data.
    options.initialChartData = pageData(7);
    flushSync();
    await vi.advanceTimersByTimeAsync(0);

    expect(insulinOf(engine)).toEqual([7]);
    expect(calls()).toBe(0);
  });

  it("waits for data still on its way behind the page, and reads none", async () => {
    const options = reactiveOptions(null);
    options.initialDataPending = true;
    const { engine } = await mount(undefined, undefined, options);
    await vi.advanceTimersByTimeAsync(5 * SECOND);
    expect(calls()).toBe(0);

    options.initialChartData = pageData(7);
    options.initialDataPending = false;
    flushSync();
    await vi.advanceTimersByTimeAsync(0);

    expect(insulinOf(engine)).toEqual([7]);
    expect(calls()).toBe(0);
  });

  describe("over page data", () => {
    const at = (minutesAgo: number, insulin: number) => ({
      time: new Date(Date.now() - minutesAgo * MINUTE),
      insulin,
    });
    const holding = (...bolusMarkers: ReturnType<typeof at>[]) => ({
      ...noData(),
      bolusMarkers: bolusMarkers as never,
    });
    const serve = (data: () => Served) =>
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(data)) as never);
    const oldest = 48 * 60 - 1;

    it("shows a late change to the oldest minute the overview can pan to", async () => {
      const { engine, store } = await mount(holding(at(oldest, 5), at(1, 7)));
      serve(() => holding(at(oldest, 6), at(1, 7)));

      store.noteTreatmentWrite();
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(1);
      expect(spanHours(0)).toBeCloseTo(48, 0);
      expect(insulinOf(engine)).toEqual([6, 7]);
    });

    it("leaves no gap after a sleep of any length", async () => {
      const { engine } = await mount(holding(at(1, 7)));
      vi.setSystemTime(Date.now() + 40 * HOUR);
      serve(() => holding(at(40 * 60, 7), at(20 * 60, 4), at(1, 2)));

      document.dispatchEvent(new Event("visibilitychange"));
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      const [{ startTime, endTime }] = vi.mocked(getChartData).mock.calls[0];
      expect(startTime).toBeLessThanOrEqual(Date.now() - 48 * HOUR + 3 * SECOND);
      expect(endTime).toBeGreaterThanOrEqual(Date.now() - 3 * SECOND);
      expect(insulinOf(engine)).toEqual([7, 4, 2]);
    });

    it("drops what has left the window, with the peaks and flags it set", async () => {
      const initial = holding(at(oldest, 5));
      initial.basalSeries = [
        { timestamp: Date.now() - 47 * HOUR, rate: 5, scheduledRate: 1 },
      ] as never;
      Object.assign(initial, {
        maxBasalRate: 5,
        maxCob: 90,
        maxIob: 12,
        iobMissingSettings: [MissingTherapySetting.InsulinActionTime],
        cobMissingSettings: ["carb_ratio"],
      });
      const { engine, store } = await mount(initial);
      expect(engine.maxBasalRate).toBe(5);
      serve(() => ({ ...noData(), maxBasalRate: 1, maxCob: 20, maxIob: 2 }));

      store.noteTreatmentWrite();
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(engine.serverChartData).toMatchObject({
        bolusMarkers: [],
        basalSeries: [],
        maxBasalRate: 1,
        maxCob: 20,
        maxIob: 2,
        iobMissingSettings: [],
        cobMissingSettings: [],
      });
    });

    describe("that is reloaded while a refresh is out", () => {
      /** A refresh for a write, read at 100 on the server's clock, crossed by a reload. */
      async function cross(reloadReadAt: number) {
        const options = reactiveOptions({ ...noData(), readAt: 0 });
        const { engine, store } = await mount(undefined, undefined, options);
        const slow = deferredQuery<Served>();
        vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
        store.noteTreatmentWrite();
        await vi.advanceTimersByTimeAsync(3 * SECOND);

        options.initialChartData = { ...pageData(7), readAt: reloadReadAt };
        flushSync();
        expect(insulinOf(engine)).toEqual([7]);
        slow.settle({ ...pageData(99), readAt: 100 });
        await vi.advanceTimersByTimeAsync(3 * SECOND);
        expect(calls()).toBe(1);
        return engine;
      }

      it("still takes the refresh when the page data was read before it", async () => {
        expect(insulinOf(await cross(50))).toEqual([99]);
      });

      it("keeps the page data when it was read after the refresh", async () => {
        expect(insulinOf(await cross(150))).toEqual([7]);
      });
    });

    it("keeps page data over an older refresh that lands after a reload that brought none", async () => {
      const options = reactiveOptions({ ...noData(), readAt: 0 });
      const { engine, store } = await mount(undefined, undefined, options);
      const slow = deferredQuery<Served>();
      vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
      store.noteTreatmentWrite();
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      options.initialChartData = { ...pageData(7), readAt: 100 };
      flushSync();
      options.initialChartData = null;
      flushSync();
      slow.settle({ ...pageData(99), readAt: 90 });
      await vi.advanceTimersByTimeAsync(0);

      expect(insulinOf(engine)).toEqual([7]);
    });

    it("keeps a refresh over page data that was read earlier and lands later, and reads again", async () => {
      const options = reactiveOptions({ ...noData(), readAt: 0 });
      const { engine, store } = await mount(undefined, undefined, options);
      const early = Date.now();
      store.noteTreatmentWrite();
      await vi.advanceTimersByTimeAsync(3 * SECOND);
      expect(insulinOf(engine)).toEqual([2]);

      options.initialChartData = { ...pageData(7), readAt: early };
      flushSync();
      expect(insulinOf(engine)).toEqual([2]);
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(2);
    });

    it("takes a refresh after the server's clock is set back", async () => {
      const { engine, store } = await mount({ ...noData(), readAt: Date.now() + HOUR });

      store.noteTreatmentWrite();
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(insulinOf(engine)).toEqual([2]);
    });

    it("keeps the chart and reads again when a reload brings none", async () => {
      const options = reactiveOptions(pageData(7));
      const { engine } = await mount(undefined, undefined, options);

      options.initialChartData = null;
      flushSync();
      expect(insulinOf(engine)).toEqual([7]);
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(1);
      expect(spanHours(0)).toBeCloseTo(48, 0);
      expect(insulinOf(engine)).toEqual([2]);
    });
  });

  it("clears the error of its own failed read when page data arrives", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const options = reactiveOptions(null);
    const { engine } = await mount(
      undefined,
      undefined,
      options,
      remoteQueryError(new Error("down"))
    );
    expect(engine.chartDataError).not.toBeNull();

    options.initialChartData = pageData(7);
    flushSync();
    await vi.advanceTimersByTimeAsync(0);

    expect(insulinOf(engine)).toEqual([7]);
    expect(engine.chartDataError).toBeNull();
    vi.restoreAllMocks();
  });

  it("does not refresh for a change the store made before the data on its way landed", async () => {
    const options = reactiveOptions(null);
    options.initialDataPending = true;
    const { store } = await mount(undefined, undefined, options);
    store.boluses = [{ id: "before" }];
    await vi.advanceTimersByTimeAsync(SECOND);

    options.initialChartData = pageData(7);
    options.initialDataPending = false;
    flushSync();
    await vi.advanceTimersByTimeAsync(5 * SECOND);

    expect(calls()).toBe(0);
  });

  it("reads the window itself when the data on its way does not come", async () => {
    const options = reactiveOptions(null);
    options.initialDataPending = true;
    await mount(undefined, undefined, options);

    options.initialDataPending = false;
    flushSync();
    await vi.advanceTimersByTimeAsync(0);

    expect(calls()).toBe(1);
  });

  it("still refreshes when page data is replaced inside the debounce of a write", async () => {
    const options = reactiveOptions(noData());
    const { engine, store } = await mount(undefined, undefined, options);

    store.noteTreatmentWrite();
    await vi.advanceTimersByTimeAsync(1 * SECOND);
    options.initialChartData = pageData(7);
    flushSync();
    await vi.advanceTimersByTimeAsync(3 * SECOND);

    // The timer the write armed survives the replacement and its result is the latest.
    expect(calls()).toBe(1);
    expect(insulinOf(engine)).toEqual([2]);
  });

  it("refreshes when the app itself writes a treatment", async () => {
    const { store } = await mount();

    store.noteTreatmentWrite();
    await vi.advanceTimersByTimeAsync(3 * SECOND);

    expect(calls()).toBe(1);
  });

  it("refreshes when a v4 record broadcast edits a record in place", async () => {
    const at = Date.now();
    const { store } = await mount(undefined, (s) => {
      s.boluses = [
        { id: "b1", insulin: 1, mills: at - 1 * MINUTE },
        { id: "b2", insulin: 2, mills: at - 2 * MINUTE },
        { id: "b3", insulin: 3, mills: at - 3 * MINUTE },
      ];
    });
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    const before = calls();

    socketHandlers.update({
      colName: "care",
      recordType: "bolus",
      doc: { id: "b2", insulin: 5, mills: at - 2 * MINUTE },
    });
    await vi.advanceTimersByTimeAsync(3 * SECOND);

    expect(store.boluses.map((b) => b.insulin)).toEqual([1, 5, 3]);
    expect(calls()).toBe(before + 1);
  });

  describe("over a reading the store holds", () => {
    const held = (id: string, minutesAgo: number, sgv: number): Entry => ({
      _id: id,
      type: "sgv",
      mills: Date.now() - minutesAgo * MINUTE,
      sgv,
    });

    it.each([
      ["deleted", () => socketHandlers.delete, 120],
      ["edited", () => socketHandlers.update, 60],
    ])("refreshes within seconds when it is %s", async (_change, handler, sgv) => {
      await mount(undefined, (s) => (s.entries = [held("e1", 5, 120), held("e2", 10, 110)]));
      await vi.advanceTimersByTimeAsync(3 * SECOND);
      const before = calls();

      handler()({ colName: "entries", doc: { ...held("e1", 5, sgv), _id: "e1" } });
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(before + 1);
    });

    it("does not refresh for a new reading", async () => {
      const { store } = await mount(undefined, (s) => (s.entries = [held("e1", 5, 120)]));
      await vi.advanceTimersByTimeAsync(3 * SECOND);
      const before = calls();

      socketHandlers.create({ colName: "entries", doc: held("e2", 0, 125) });
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(store.entries).toHaveLength(2);
      expect(calls()).toBe(before);
    });
  });

  it("refreshes when a legacy treatments socket event is created, edited or deleted", async () => {
    await mount();
    const deliver = (kind: "create" | "update" | "delete") =>
      socketHandlers[kind]({ colName: "treatments", doc: { _id: "t1" } });

    deliver("update");
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    expect(calls()).toBe(1);
    deliver("delete");
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    expect(calls()).toBe(2);
    deliver("create");
    await vi.advanceTimersByTimeAsync(3 * SECOND);
    expect(calls()).toBe(3);
  });

  describe("after the engine's own first read", () => {
    const own = (more: Partial<ChartDataEngineOptions> = {}) => {
      const options = $state<ChartDataEngineOptions>({
        focusHours: 3,
        enablePredictions: false,
        ...more,
      });
      return options;
    };
    /** Runs the store's clock beside the timers, as production does. */
    async function pass(store: Store, ms: number) {
      for (let left = ms; left > 0; left -= SECOND) {
        await vi.advanceTimersByTimeAsync(Math.min(SECOND, left));
        store.now = Date.now();
        flushSync();
      }
      await vi.advanceTimersByTimeAsync(0);
    }

    beforeEach(() => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date("2026-03-04T10:01:00Z"));
    });
    afterEach(() => {
      vi.restoreAllMocks();
    });

    async function mountOwn(options = own(), firstRead?: unknown) {
      const mounted = await mount(undefined, undefined, options, firstRead);
      await pass(mounted.store, SECOND);
      return mounted;
    }

    it("shows a new bolus about two seconds later", async () => {
      const { engine, store } = await mountOwn();
      expect(calls()).toBe(1);
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => pageData(9))) as never);

      store.boluses = [{ id: "new" }];
      await pass(store, SECOND);
      expect(calls()).toBe(1);
      await pass(store, 2 * SECOND);

      expect(calls()).toBe(2);
      expect(insulinOf(engine)).toEqual([9]);
    });

    it("reads once per five minutes, not twice", async () => {
      const { store } = await mountOwn();

      await pass(store, 5 * MINUTE + 10 * SECOND);
      expect(calls()).toBe(2);
      await pass(store, 5 * MINUTE);
      expect(calls()).toBe(3);
    });

    it("refreshes for a change made while the first read was out", async () => {
      const slow = deferredQuery<Served>();
      const { engine, store } = await mountOwn(own(), slow.query);

      store.boluses = [{ id: "during" }];
      await pass(store, 5 * SECOND);
      expect(calls()).toBe(1);
      slow.settle(pageData(1));
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(2);
      expect(insulinOf(engine)).toEqual([2]);
    });

    it("recovers from a failed first read without a reload, then refreshes as usual", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      const { engine, store } = await mountOwn(own(), remoteQueryError(new Error("down")));
      expect(engine.chartDataError).not.toBeNull();

      store.boluses = [{ id: "while-failed" }];
      await pass(store, 5 * MINUTE);
      expect(calls()).toBe(2);
      expect(engine.chartDataError).toBeNull();
      expect(insulinOf(engine)).toEqual([2]);

      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);
      expect(calls()).toBe(3);
    });

    it.each([
      ["in the past", 30 * HOUR, 6 * HOUR],
      ["that reaches past now", 3 * HOUR, -3 * HOUR],
    ])("never refreshes a named range %s", async (_, fromAgo, toAgo) => {
      const { store } = await mountOwn(
        own({
          dateRange: { from: new Date(Date.now() - fromAgo), to: new Date(Date.now() - toAgo) },
        })
      );
      expect(calls()).toBe(1);

      store.boluses = [{ id: "new" }];
      await pass(store, 11 * MINUTE);

      expect(calls()).toBe(1);
    });

    it("reads a changed range, and refreshes again once back on the live window", async () => {
      const day = (daysAgo: number) => ({
        from: new Date(Date.now() - (daysAgo + 1) * 24 * HOUR),
        to: new Date(Date.now() - daysAgo * 24 * HOUR),
      });
      const options = own({ dateRange: day(3) });
      const { store } = await mountOwn(options);

      options.dateRange = day(2);
      await pass(store, SECOND);
      expect(calls()).toBe(2);
      expect(spanHours(1)).toBeCloseTo(24, 0);

      options.dateRange = undefined;
      await pass(store, SECOND);
      expect(calls()).toBe(3);

      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);
      expect(calls()).toBe(4);
    });

    it("draws the range chosen last, though the answer for the one before comes later", async () => {
      const endingDaysAgo = (days: number) => ({
        from: new Date(Date.now() - (days + 1) * 24 * HOUR),
        to: new Date(Date.now() - days * 24 * HOUR),
      });
      const slow = deferredQuery<Served>();
      const options = own({ dateRange: endingDaysAgo(3) });
      const { engine, store } = await mountOwn(options, slow.query);

      options.dateRange = endingDaysAgo(2);
      await pass(store, SECOND);
      expect(insulinOf(engine)).toEqual([2]);
      slow.settle(pageData(99));
      await pass(store, SECOND);

      expect(insulinOf(engine)).toEqual([2]);
    });

    it("reads a range named after the live window was read", async () => {
      const options = own();
      const { store } = await mountOwn(options);

      const from = Date.now() - 48 * HOUR;
      options.dateRange = { from: new Date(from), to: new Date(from + 24 * HOUR) };
      await pass(store, SECOND);

      expect(calls()).toBe(2);
      expect(spanHours(1)).toBeCloseTo(24, 0);
    });

    it("reads once when the store's own initial load lands after it", async () => {
      const { store } = await mount(undefined, (s) => (s.boluses = [{ id: "loaded" }]), own());
      await pass(store, 5 * SECOND);

      expect(calls()).toBe(1);
    });

    it("counts the age of its data from its read, not from when the engine was made", async () => {
      const options = own({ dateRange: { from: new Date(0), to: new Date(HOUR) } });
      const { store } = await mountOwn(options);
      vi.setSystemTime(Date.now() + 10 * HOUR);
      store.now = Date.now();
      options.dateRange = undefined;
      await pass(store, SECOND);
      expect(calls()).toBe(2);

      document.dispatchEvent(new Event("visibilitychange"));
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(2);
    });

    const withBoluses = (...at: [minutesAgo: number, insulin: number][]) => {
      const data = pageData(0);
      data.bolusMarkers = at.map(([minutesAgo, units]) => ({
        time: new Date(Date.now() - minutesAgo * MINUTE),
        insulin: units,
      })) as never;
      return data;
    };

    it("shows a treatment added late, and drops a deleted one, to the oldest minute it draws", async () => {
      const oldest = 12 * 60 - 1;
      const { engine, store } = await mountOwn(
        own({ focusHours: 12 }),
        remoteQuery(() => withBoluses([10 * 60, 5], [1, 1]))
      );
      expect(insulinOf(engine)).toEqual([5, 1]);
      const now = withBoluses([oldest, 3], [1, 1]);
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => now)) as never);

      store.noteTreatmentWrite();
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(2);
      expect(insulinOf(engine)).toEqual([3, 1]);
      expect(vi.mocked(getChartData).mock.calls[1][0].endTime).toBeGreaterThanOrEqual(Date.now());
    });

    it("reaches back six hours when its own read is narrower", async () => {
      const { store } = await mountOwn();

      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);

      expect(spanHours(1)).toBeCloseTo(6, 0);
    });

    it("takes a target range changed since its read", async () => {
      const target = (targetLow: number) => {
        const data = pageData(1);
        data.thresholds = { ...data.thresholds, targetLow };
        return data;
      };
      const { engine, store } = await mountOwn(
        own(),
        remoteQuery(() => target(90))
      );
      expect(engine.thresholds?.targetLow).toBe(90);
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => target(100))) as never);

      await pass(store, 5 * MINUTE + 10 * SECOND);

      expect(engine.thresholds?.targetLow).toBe(100);
    });

    describe("when a wider read is abandoned before it lands", () => {
      /** Asks for 12 hours, whose read never answers, runs `meanwhile`, and goes back to 3. */
      async function abandonWiderRead(
        options: ChartDataEngineOptions,
        store: Store,
        meanwhile = () => {}
      ) {
        vi.mocked(getChartData).mockImplementationOnce((() => pendingQuery()) as never);
        const before = calls();
        options.focusHours = 12;
        await pass(store, SECOND);
        expect(calls()).toBe(before + 1);
        meanwhile();
        options.focusHours = 3;
        await pass(store, 3 * SECOND);
        return calls() - before - 1;
      }

      it("asks again for a change whose refresh was still to start", async () => {
        const options = own();
        const { store } = await mountOwn(options);
        store.boluses = [{ id: "new" }];
        await pass(store, SECOND);

        expect(await abandonWiderRead(options, store)).toBe(1);
      });

      it("asks again for a change whose refresh was out", async () => {
        const options = own();
        const { engine, store } = await mountOwn(options);
        const slow = deferredQuery<Served>();
        vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
        store.boluses = [{ id: "new" }];
        await pass(store, 3 * SECOND);

        expect(await abandonWiderRead(options, store)).toBe(1);
        slow.settle(pageData(99));
        await pass(store, SECOND);
        expect(insulinOf(engine)).toEqual([2]);
      });

      it("refreshes for a change made while that read was out", async () => {
        const options = own();
        const { store } = await mountOwn(options);

        const reads = await abandonWiderRead(options, store, () => {
          store.boluses = [{ id: "during" }];
        });

        expect(reads).toBe(1);
      });

      it("reads nothing more when a refresh had already brought the change", async () => {
        const options = own();
        const { store } = await mountOwn(options);
        store.boluses = [{ id: "new" }];
        await pass(store, 3 * SECOND);
        expect(calls()).toBe(2);

        expect(await abandonWiderRead(options, store)).toBe(0);
      });

      it("reads nothing more when a wider read had already brought the change", async () => {
        const options = own({ focusHours: 1 });
        const { store } = await mountOwn(options);
        store.boluses = [{ id: "new" }];
        await pass(store, SECOND);
        options.focusHours = 3;
        await pass(store, 3 * SECOND);
        expect(calls()).toBe(2);

        expect(await abandonWiderRead(options, store)).toBe(0);
      });

      it("refreshes for a change made while a named range was read and left", async () => {
        const options = own();
        const { store } = await mountOwn(options);
        vi.mocked(getChartData).mockImplementationOnce((() => pendingQuery()) as never);
        options.dateRange = { from: new Date(0), to: new Date(HOUR) };
        await pass(store, SECOND);
        expect(calls()).toBe(2);

        store.boluses = [{ id: "during" }];
        await pass(store, SECOND);
        options.dateRange = undefined;
        await pass(store, 3 * SECOND);

        expect(calls()).toBe(3);
        expect(spanHours(2)).toBeCloseTo(6, 0);
      });
    });

    it("refreshes again when a change is undone while its refresh is out", async () => {
      const { store } = await mountOwn();
      vi.mocked(getChartData).mockImplementationOnce((() => pendingQuery()) as never);
      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);
      expect(calls()).toBe(2);

      store.boluses = [];
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(3);
    });

    it("reads again for a wider lookback, and not for a narrower one", async () => {
      const options = own();
      const { store } = await mountOwn(options);

      options.focusHours = 12;
      await pass(store, SECOND);
      expect(calls()).toBe(2);
      expect(spanHours(1)).toBeGreaterThanOrEqual(12);

      options.focusHours = 6;
      await pass(store, SECOND);
      expect(calls()).toBe(2);
    });

    it("does not let a refresh that was out overwrite a later read of a wider window", async () => {
      const options = own();
      const { engine, store } = await mountOwn(options);
      const slow = deferredQuery<Served>();
      vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);
      expect(calls()).toBe(2);

      options.focusHours = 12;
      await pass(store, SECOND);
      slow.settle(pageData(99));
      await pass(store, SECOND);

      expect(insulinOf(engine)).toEqual([2]);
    });

    it("holds the refresh while a wider window is being read, so the two never cross", async () => {
      const options = own();
      const { engine, store } = await mountOwn(options);
      const slow = deferredQuery<Served>();
      vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
      options.focusHours = 12;
      await pass(store, SECOND);
      expect(calls()).toBe(2);

      store.boluses = [{ id: "new" }];
      await pass(store, 5 * SECOND);
      expect(calls()).toBe(2);
      slow.settle(pageData(1));
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(3);
      expect(insulinOf(engine)).toEqual([2]);
    });

    it("does not blank the chart when a narrower window follows a failed wider read", async () => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      const options = own();
      const { engine, store } = await mountOwn(options);
      vi.mocked(getChartData).mockImplementationOnce((() =>
        remoteQueryError(new Error("down"))) as never);
      options.focusHours = 12;
      await pass(store, SECOND);
      expect(engine.serverChartData).toBeNull();

      options.focusHours = 3;
      await pass(store, SECOND);

      expect(insulinOf(engine)).toEqual([2]);
      expect(engine.chartDataError).toBeNull();
    });

    it("reads the page data's whole window when it lands while a narrower refresh is out", async () => {
      const options = own();
      const { engine, store } = await mountOwn(options);
      const slow = deferredQuery<Served>();
      vi.mocked(getChartData).mockImplementationOnce((() => slow.query) as never);
      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);
      expect(spanHours(1)).toBeCloseTo(6, 0);

      options.initialChartData = pageData(7);
      await pass(store, SECOND);
      slow.settle(pageData(9));
      await pass(store, SECOND);
      expect(insulinOf(engine)).toEqual([7]);
      await pass(store, 3 * SECOND);

      expect(calls()).toBe(3);
      expect(spanHours(2)).toBeCloseTo(48, 0);
      expect(insulinOf(engine)).toEqual([2]);
    });

    it("drops what has left the window, and the peak it set", async () => {
      const peak = pageData(1);
      peak.basalSeries = [
        { timestamp: Date.now() - 170 * MINUTE, rate: 5, scheduledRate: 1 },
      ] as never;
      peak.maxBasalRate = 5;
      const { engine, store } = await mountOwn(
        own(),
        remoteQuery(() => peak)
      );
      expect(engine.maxBasalRate).toBe(5);
      const later = pageData(2);
      later.maxBasalRate = 1;
      vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => later)) as never);

      vi.setSystemTime(Date.now() + 7 * HOUR);
      store.now = Date.now();
      store.boluses = [{ id: "new" }];
      await pass(store, 3 * SECOND);

      expect(engine.serverChartData?.basalSeries).toEqual([]);
      expect(engine.maxBasalRate).toBe(1);
    });

    describe.each([
      ["shorter than its window", 23],
      ["longer than its window", 30],
    ])("after a sleep %s", (_, hours) => {
      async function wake(store: Store) {
        vi.setSystemTime(Date.now() + hours * HOUR);
        store.now = Date.now();
        document.dispatchEvent(new Event("visibilitychange"));
        await pass(store, 3 * SECOND);
      }

      it("brings the whole window with one refresh", async () => {
        const { engine, store } = await mountOwn(own({ focusHours: 24 }));
        const woken = Date.now() + hours * HOUR;
        const during = pageData(0);
        during.bolusMarkers = [23, 1].map((hoursAgo) => ({
          time: new Date(woken - hoursAgo * HOUR),
          insulin: hoursAgo,
        })) as never;
        vi.mocked(getChartData).mockImplementation((() => remoteQuery(() => during)) as never);

        await wake(store);

        expect(calls()).toBe(2);
        expect(spanHours(1)).toBeGreaterThanOrEqual(24);
        expect(insulinOf(engine)).toEqual([23, 1]);
      });

      it("keeps the chart when that refresh fails", async () => {
        vi.spyOn(console, "error").mockImplementation(() => {});
        const { engine, store } = await mountOwn(own({ focusHours: 24 }));
        vi.mocked(getChartData).mockImplementationOnce((() =>
          remoteQueryError(new Error("offline"))) as never);

        await wake(store);

        expect(calls()).toBe(2);
        expect(engine.serverChartData).not.toBeNull();
        expect(engine.chartDataError).toBeNull();
      });
    });
  });

  describe("in a hidden tab", () => {
    let visibility = "visible";
    const setVisibility = (value: "visible" | "hidden") => {
      visibility = value;
      document.dispatchEvent(new Event("visibilitychange"));
    };

    beforeEach(() => {
      visibility = "visible";
      Object.defineProperty(document, "visibilityState", {
        configurable: true,
        get: () => visibility,
      });
    });
    afterEach(() => {
      Reflect.deleteProperty(document, "visibilityState");
    });

    it("skips the fallback fetch and refreshes once the tab is visible again", async () => {
      await mount();
      setVisibility("hidden");

      await vi.advanceTimersByTimeAsync(11 * MINUTE);
      expect(calls()).toBe(0);

      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(3 * SECOND);
      expect(calls()).toBe(1);
    });

    it("refreshes on becoming visible after a freeze that ran none of its timers", async () => {
      await mount();
      setVisibility("hidden");
      vi.setSystemTime(Date.now() + 60 * MINUTE);

      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(1);
    });

    it("still refreshes page data after a sleep longer than the drawn window", async () => {
      await mount();
      setVisibility("hidden");
      vi.setSystemTime(Date.now() + 10 * HOUR);

      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(1);
    });

    it("does not refresh on becoming visible soon after a refresh", async () => {
      await mount();
      await vi.advanceTimersByTimeAsync(5 * MINUTE + SECOND);
      expect(calls()).toBe(1);

      setVisibility("hidden");
      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(1);
    });

    it("does not refresh on becoming visible when nothing was skipped", async () => {
      await mount();
      setVisibility("hidden");
      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(3 * SECOND);

      expect(calls()).toBe(0);
    });
  });
});

describe("chart data engine — fetch range", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("retries a failed read when the clock leaves its five-minute bucket, and not before", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    let store!: { now: number };
    const bucket = Math.floor(Date.now() / (5 * MINUTE)) * 5 * MINUTE;
    vi.mocked(getChartData).mockClear();
    vi.mocked(getChartData).mockReturnValueOnce(remoteQueryError(new Error("down")) as never);
    await render(Harness, {
      props: {
        entries: [],
        options: { enablePredictions: false, focusHours: 3 },
        onengine: () => {},
        onstore: (s: { now: number }) => {
          store = s;
          s.now = bucket + 1 * MINUTE;
        },
      },
    });
    await vi.waitFor(() => expect(getChartData).toHaveBeenCalledTimes(1));

    store.now = bucket + 2 * MINUTE;
    await new Promise((r) => setTimeout(r, 50));
    expect(getChartData).toHaveBeenCalledTimes(1);

    store.now = bucket + 6 * MINUTE;
    await vi.waitFor(() => expect(getChartData).toHaveBeenCalledTimes(2));
  });
});
