import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { PAIR_HOLD_MS, displayedGlucose, keepSummaryFresh } from "./current-glucose-status.svelte";

interface Summary {
  current?: { mills: number; sgv: number; status?: GlucoseStatus; delta?: number };
}

const holder = vi.hoisted(() => ({
  state: undefined as { current?: Summary } | undefined,
  refresh: vi.fn(() => Promise.resolve()),
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSummary: () => remoteQuery(() => holder.state?.current, { set: () => {} }),
  };
});
vi.mock("#lib/api/summary-read.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    readSummary: remoteCommand(async () => {
      await holder.refresh();
      return holder.state?.current ?? {};
    }),
  };
});

const summaryState = $state<{ current?: Summary }>({});
holder.state = summaryState;

const source = $state({
  currentEntry: null as { mills: number; sgv: number; outsideSensorRange?: string } | null,
  firstReading: null,
  currentBG: 0,
  direction: "",
  statusRevision: 0,
  newestReadings: "",
  heldReading: null,
  glucoseFailed: false,
  readFailed: (list: string) => list === "glucose" && source.glucoseFailed,
  glucoseRefused: false,
  readRefused: (list: string) => list === "glucose" && source.glucoseRefused,
});

const roots: Array<() => void> = [];

function mount() {
  let pair!: ReturnType<typeof displayedGlucose>;
  roots.push(
    $effect.root(() => {
      keepSummaryFresh(source, () => true);
      pair = displayedGlucose(source as never);
    })
  );
  flushSync();
  return pair;
}

function reading(mills: number, bg: number, direction = "Flat") {
  source.currentEntry = { mills, sgv: bg };
  source.currentBG = bg;
  source.direction = direction;
  flushSync();
}

/** The summary read for the store's reading at `mills`, or for `sgv` when it differs. */
function summaryLands(
  mills: number,
  status: GlucoseStatus,
  delta?: number,
  sgv = source.currentBG
) {
  summaryState.current = { current: { mills, sgv, status, delta } };
  flushSync();
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
  summaryState.current = undefined;
  source.currentEntry = null;
  source.currentBG = 0;
  source.glucoseFailed = false;
  source.glucoseRefused = false;
});

afterEach(() => {
  while (roots.length) roots.pop()!();
  holder.refresh.mockReset();
  holder.refresh.mockImplementation(() => Promise.resolve());
  vi.useRealTimers();
});

describe("displayedGlucose", () => {
  it("says the readings did not load while the store's glucose read is failed", () => {
    const pair = mount();
    expect(pair.readFailed).toBe(false);

    source.glucoseFailed = true;
    flushSync();

    expect(pair.readFailed).toBe(true);
    expect(pair.value).toBeNull();
  });

  it("says the viewer may not read the readings while the store's glucose read is refused", () => {
    const pair = mount();
    expect(pair.readRefused).toBe(false);

    source.glucoseRefused = true;
    flushSync();

    expect(pair.readRefused).toBe(true);
    expect(pair.readFailed).toBe(false);
  });

  it("has no status for a reading without a value, whatever the server says of a 0", () => {
    const pair = mount();
    reading(1000, 0);
    summaryLands(1000, GlucoseStatus.UrgentLow);

    expect(pair.value).toBeNull();
    expect(pair.status).toBeUndefined();
  });

  it("does not say the readings are refused when there is no store", () => {
    let pair!: ReturnType<typeof displayedGlucose>;
    roots.push(
      $effect.root(() => {
        pair = displayedGlucose(null);
      })
    );

    expect(pair.readRefused).toBe(false);
  });

  it("does not say the readings failed when there is no store", () => {
    let pair!: ReturnType<typeof displayedGlucose>;
    roots.push(
      $effect.root(() => {
        pair = displayedGlucose(null);
      })
    );

    expect(pair.readFailed).toBe(false);
  });

  it("shows the first reading with no status until its summary lands", () => {
    const pair = mount();
    reading(1_000_000, 100);

    expect(pair.currentBG).toBe(100);
    expect(pair.status).toBeUndefined();

    summaryLands(1_000_000, GlucoseStatus.InRange);
    expect(pair.status).toBe(GlucoseStatus.InRange);
  });

  it("shows no change until the server gives one for the reading", () => {
    const pair = mount();
    reading(1_000_000, 100);
    expect(pair.bgDelta).toBeNull();

    summaryLands(1_000_000, GlucoseStatus.InRange, 2);
    expect(pair.bgDelta).toBe(2);
  });

  it("keeps the change with the reading it belongs to while the next one waits", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2);

    reading(1_300_000, 250);
    expect([pair.currentBG, pair.bgDelta]).toEqual([100, 2]);

    summaryLands(1_300_000, GlucoseStatus.High, 150);
    expect([pair.currentBG, pair.bgDelta]).toEqual([250, 150]);
  });

  it("keeps the trend with the reading it belongs to while the next one waits", () => {
    const pair = mount();
    reading(1_000_000, 100, "Flat");
    summaryLands(1_000_000, GlucoseStatus.InRange);

    reading(1_300_000, 250, "DoubleUp");
    expect([pair.currentBG, pair.direction]).toEqual([100, "Flat"]);

    summaryLands(1_300_000, GlucoseStatus.High);
    expect([pair.currentBG, pair.direction]).toEqual([250, "DoubleUp"]);
  });

  it("keeps LOW or HIGH with the reading it belongs to while the next one waits", () => {
    const pair = mount();
    source.currentEntry = { mills: 1_000_000, sgv: 401, outsideSensorRange: "Above" };
    source.currentBG = 401;
    flushSync();
    expect(pair.outsideSensorRange).toBe(SensorRangeSide.Above);
    summaryLands(1_000_000, GlucoseStatus.UrgentHigh);

    reading(1_300_000, 390);
    expect([pair.currentBG, pair.outsideSensorRange]).toEqual([401, SensorRangeSide.Above]);

    summaryLands(1_300_000, GlucoseStatus.UrgentHigh);
    expect([pair.currentBG, pair.outsideSensorRange]).toEqual([390, undefined]);
  });

  it("shows no change, not the previous one, once the hold expires", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2);
    reading(1_300_000, 250);

    vi.advanceTimersByTime(PAIR_HOLD_MS);
    flushSync();

    expect([pair.currentBG, pair.bgDelta]).toEqual([250, null]);
  });

  it("reads the summary again for a corrected value, and never gives it the old change", async () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2);
    // A read in flight would hold the next one back until it ends.
    await vi.advanceTimersByTimeAsync(0);
    holder.refresh.mockClear();

    reading(1_000_000, 150);
    expect(holder.refresh).toHaveBeenCalledTimes(1);
    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([100, 2, GlucoseStatus.InRange]);

    summaryLands(1_000_000, GlucoseStatus.High, 52);
    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([150, 52, GlucoseStatus.High]);
  });

  it("never gives a reading it returned to the other reading's change, and reads its own again", async () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2);
    await vi.advanceTimersByTimeAsync(0);
    reading(1_000_000, 150);
    await vi.advanceTimersByTimeAsync(0);
    reading(1_000_000, 100);
    holder.refresh.mockClear();

    summaryLands(1_000_000, GlucoseStatus.High, 52, 150);
    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([100, null, undefined]);
    expect(holder.refresh).toHaveBeenCalledTimes(1);

    summaryLands(1_000_000, GlucoseStatus.InRange, 2);
    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([100, 2, GlucoseStatus.InRange]);
  });

  it("shows a corrected value with no change or status once the hold expires", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2);

    reading(1_000_000, 150);
    vi.advanceTimersByTime(PAIR_HOLD_MS);
    flushSync();

    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([150, null, undefined]);
  });

  it("shows no change or status while the summary describes the value before a correction", () => {
    const pair = mount();
    reading(1_000_000, 150);
    summaryLands(1_000_000, GlucoseStatus.InRange, 2, 100);

    expect([pair.currentBG, pair.bgDelta, pair.status]).toEqual([150, null, undefined]);
  });

  it("reports no delta for a held reading that had none, not the new reading's", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);

    reading(1_300_000, 250);
    expect(pair.currentBG).toBe(100);
    expect(pair.bgDelta).toBeNull();
  });

  it("holds the previous value and status until the summary matches the new reading", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);

    reading(1_300_000, 250);
    expect(pair.currentBG).toBe(100);
    expect(pair.status).toBe(GlucoseStatus.InRange);
    expect(pair.mills).toBe(1_000_000);

    summaryLands(1_300_000, GlucoseStatus.High);
    expect(pair.currentBG).toBe(250);
    expect(pair.status).toBe(GlucoseStatus.High);
  });

  it("falls back to the new value with no status after 5 seconds without its summary", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    reading(1_300_000, 250);

    vi.advanceTimersByTime(4_999);
    flushSync();
    expect(pair.currentBG).toBe(100);

    vi.advanceTimersByTime(1);
    flushSync();
    expect(pair.currentBG).toBe(250);
    expect(pair.status).toBeUndefined();
  });

  it("falls back at once when the refresh rejects", async () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    holder.refresh.mockImplementation(() => Promise.reject(new Error("down")));

    reading(1_300_000, 250);
    await vi.advanceTimersByTimeAsync(0);
    flushSync();

    expect(pair.currentBG).toBe(250);
    expect(pair.status).toBeUndefined();
  });

  it("does not hold a previous reading that was already stale", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);

    reading(1_000_000 + 13 * 60 * 1000, 250);

    expect(pair.currentBG).toBe(250);
    expect(pair.status).toBeUndefined();
  });

  it("does not bring an older reading back after a hold expired (refresh hangs)", () => {
    holder.refresh.mockImplementation(() => new Promise(() => {}));
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);

    reading(1_060_000, 60);
    expect(pair.currentBG).toBe(100);
    vi.advanceTimersByTime(PAIR_HOLD_MS);
    flushSync();
    expect(pair.currentBG).toBe(60);
    expect(pair.status).toBeUndefined();

    reading(1_120_000, 50);
    expect(pair.currentBG).toBe(50);
    expect(pair.mills).toBe(1_120_000);
    expect(pair.status).toBeUndefined();
  });

  it("does not bring an older reading back after a failed refresh", async () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);

    holder.refresh.mockImplementation(() => Promise.reject(new Error("down")));
    reading(1_300_000, 60);
    await vi.advanceTimersByTimeAsync(0);
    flushSync();
    expect(pair.currentBG).toBe(60);

    holder.refresh.mockImplementation(() => new Promise(() => {}));
    reading(1_000_000 + 590_000, 55);
    expect(pair.currentBG).toBe(55);
    expect(pair.status).toBeUndefined();
  });

  function observe(pair: ReturnType<typeof displayedGlucose>) {
    const seen: Array<[number, GlucoseStatus | undefined]> = [];
    let value!: () => number;
    let status!: () => GlucoseStatus | undefined;
    roots.push(
      $effect.root(() => {
        const v = $derived(pair.currentBG);
        const s = $derived(pair.status);
        value = () => v;
        status = () => s;
        $effect(() => {
          seen.push([v, s]);
        });
      })
    );
    flushSync();
    return { seen, value, status };
  }

  it("flips value and status together through a derived when the timer fires", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    reading(1_400_000, 250);
    const view = observe(pair);
    expect(view.seen.at(-1)).toEqual([100, GlucoseStatus.InRange]);

    vi.advanceTimersByTime(PAIR_HOLD_MS);
    flushSync();

    expect(view.seen.at(-1)).toEqual([250, undefined]);
    expect(view.seen).not.toContainEqual([250, GlucoseStatus.InRange]);
    expect(view.seen).not.toContainEqual([100, undefined]);
  });

  it("does not expire on the clock alone: a stalled timer leaves the derived pair intact", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    reading(1_400_000, 250);
    const view = observe(pair);

    vi.setSystemTime(Date.now() + PAIR_HOLD_MS + 1);
    flushSync();

    expect([view.value(), view.status()]).toEqual([100, GlucoseStatus.InRange]);
  });

  it("expires at once on visibilitychange when the timer stalled, value and status together", () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    reading(1_400_000, 250);
    const view = observe(pair);

    vi.setSystemTime(Date.now() + PAIR_HOLD_MS + 1);
    document.dispatchEvent(new Event("visibilitychange"));
    flushSync();

    expect(view.seen.at(-1)).toEqual([250, undefined]);
    expect(view.seen).not.toContainEqual([250, GlucoseStatus.InRange]);
  });

  it("holds a fresh reading again after a failed refresh's summary lands late", async () => {
    const pair = mount();
    reading(1_000_000, 100);
    summaryLands(1_000_000, GlucoseStatus.InRange);
    holder.refresh.mockImplementation(() => Promise.reject(new Error("down")));
    reading(1_060_000, 90);
    await vi.advanceTimersByTimeAsync(0);
    flushSync();
    summaryLands(1_060_000, GlucoseStatus.InRange);

    holder.refresh.mockImplementation(() => new Promise(() => {}));
    reading(1_120_000, 80);
    expect(pair.currentBG).toBe(90);
    expect(pair.status).toBe(GlucoseStatus.InRange);
  });
});
