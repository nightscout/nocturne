import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { GlucoseStatus, PrimaryCgmState } from "@nocturne/api-client";
import { freshServerClock, serverTime } from "#lib/test-stubs/fresh-server-clock.js";
import {
  CHANGE_SETTLE_MS,
  SUMMARY_CHECK_MS,
  SUMMARY_DEADLINE_MS,
  SUMMARY_MAX_AGE_MS,
} from "./current-glucose-status.svelte";
import type { HeldReading } from "./first-reading";

type Store = typeof import("./current-glucose-status.svelte");

let cases = 0;

/** The store as a page that just loaded has it: it keeps what it knows of the clocks for good. */
async function freshStore(): Promise<Store> {
  await freshServerClock();
  return import(/* @vite-ignore */ `./current-glucose-status.svelte.ts?case=${++cases}`);
}

let store: Store;

const queries = vi.hoisted(() => ({ created: 0 }));

vi.mock(
  "#lib/stores/server-clock.svelte.js",
  () => import("#lib/test-stubs/fresh-server-clock.js")
);
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => {
    queries.created++;
    return remoteQuery(() => summary.current, {
      ready: () => summary.ready,
      loading: () => summary.loading,
      set: (answer) => {
        summary.current = answer as Answer;
        summary.loading = false;
        summary.ready = true;
      },
    });
  },
}));

vi.mock("#lib/api/summary-read.remote.js", () => ({
  readSummary: remoteCommand(async () => (await summary.read()) ?? summary.current ?? {}),
}));

interface Answer {
  current?: { mills: number; sgv: number; status?: GlucoseStatus; delta?: number };
  serverMills?: number;
  basal?: { holdsUntilMills: number };
  currentHoldsUntilMills?: number;
  primaryCgm?: { state: PrimaryCgmState };
}

// Reactive, as the real query is: the first load landing is what re-runs the check.
const summary = $state({
  ready: true,
  loading: false,
  current: undefined as Answer | undefined,
  read: vi.fn((): Promise<Answer | undefined> => Promise.resolve(undefined)),
});

interface SourceReading {
  mills?: number;
  sgv: number;
  served?: { status?: GlucoseStatus; delta?: number };
}

const source = $state({
  currentEntry: { sgv: 120 } as SourceReading,
  firstReading: null as SourceReading | null,
  statusRevision: 0,
  newestReadings: "",
  heldReading: null as HeldReading | null,
});

const roots: Array<() => void> = [];

/**
 * Each call re-runs the effect even for an equal `mills`, so a repeat reaches the already-described
 * check instead of being absorbed by `$state` equality.
 */
function startWithReading(initial: number | undefined, enabled: boolean | (() => boolean) = true) {
  source.currentEntry = { mills: initial, sgv: 120 };
  roots.push(
    $effect.root(() => {
      store.keepSummaryFresh(source, typeof enabled === "function" ? enabled : () => enabled);
    })
  );
  flushSync();
  return (mills: number | undefined, sgv = 120) => {
    source.currentEntry = { mills, sgv };
    flushSync();
  };
}

function changeRecord() {
  source.statusRevision++;
  flushSync();
}

const DOCUMENT_READING = { mills: 1000, sgv: 120, served: { status: GlucoseStatus.InRange } };

/** Shows the reading the document was rendered with. */
function showDocumentReading() {
  source.firstReading = { ...DOCUMENT_READING };
  source.currentEntry = source.firstReading;
}

/** Shows the store's own copy of the document's reading. */
function showStoreCopy() {
  source.currentEntry = { ...DOCUMENT_READING };
  flushSync();
}

/** Lets a read that has answered end. */
const answered = () => vi.advanceTimersByTimeAsync(0);

function setHidden(hidden: boolean) {
  vi.spyOn(document, "hidden", "get").mockReturnValue(hidden);
  document.dispatchEvent(new Event("visibilitychange"));
}

/** Starts with the first load in flight. */
function startLoading(enabled?: () => boolean) {
  summary.ready = false;
  summary.loading = true;
  summary.current = undefined;
  startWithReading(undefined, enabled);
}

/** Lands an answer the server gave at `serverMills`. */
function land(serverMills: number, over: Answer = {}) {
  summary.current = { serverMills, ...over };
  summary.loading = false;
  summary.ready = true;
  flushSync();
}

/** Leaves each read open until the returned function answers them. */
function openReads() {
  const open: Array<(answer: Answer) => void> = [];
  summary.read.mockImplementation(() => new Promise((resolve) => open.push(resolve)));
  return async (serverMills: number, over: Answer = {}) => {
    for (const answer of open.splice(0)) answer({ serverMills, ...over });
    await answered();
    flushSync();
  };
}

function landRefreshFor(mills: number) {
  summary.current = { current: { mills, sgv: 120 } };
}

beforeEach(async () => {
  store = await freshStore();
  vi.useFakeTimers({
    toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
  });
});

afterEach(() => {
  while (roots.length) roots.pop()!();
  vi.restoreAllMocks();
  vi.useRealTimers();
  summary.ready = true;
  summary.loading = false;
  summary.current = undefined;
  source.firstReading = null;
  source.newestReadings = "";
  source.heldReading = null;
  summary.read.mockReset();
  summary.read.mockImplementation(() => Promise.resolve(undefined));
  queries.created = 0;
});

describe("keepSummaryFresh on a reading", () => {
  it("refreshes once per new reading and never without one", async () => {
    landRefreshFor(500);
    const setMills = startWithReading(undefined);
    expect(summary.read).toHaveBeenCalledTimes(0);

    setMills(1000);
    expect(summary.read).toHaveBeenCalledTimes(1);

    landRefreshFor(1000);
    await answered();
    setMills(1000);
    expect(summary.read).toHaveBeenCalledTimes(1);

    setMills(2000);
    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("refreshes once when the value is corrected at the same time", () => {
    landRefreshFor(1000);
    const setReading = startWithReading(1000);
    expect(summary.read).not.toHaveBeenCalled();

    setReading(1000, 150);
    expect(summary.read).toHaveBeenCalledTimes(1);

    summary.current = { current: { mills: 1000, sgv: 150 } };
    setReading(1000, 150);
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("does not refresh when the summary already describes the reading", () => {
    landRefreshFor(1000);
    const setMills = startWithReading(undefined);

    setMills(1000);

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("reads once for a reading without a value, for which the summary has no current reading", async () => {
    const answerReads = openReads();
    startLoading();
    land(Date.now());
    expect(summary.read).not.toHaveBeenCalled();

    source.currentEntry = { mills: 1000, sgv: 0 };
    flushSync();
    expect(summary.read).toHaveBeenCalledTimes(1);
    await answerReads(Date.now() + 1);
    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

    expect(summary.read).toHaveBeenCalledTimes(1);
    expect(store.currentGlucoseStatus(source.currentEntry)).toBeUndefined();
  });

  it("leaves the first load as the only request", () => {
    summary.ready = false;
    summary.loading = true;

    startWithReading(1000);

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("leaves the first load as the only request when the store's copy replaces the document's reading", () => {
    startLoading();
    showDocumentReading();
    flushSync();
    showStoreCopy();

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("refreshes once more for the readings that arrive while a refresh is in flight", async () => {
    let answer!: () => void;
    summary.read.mockReturnValueOnce(new Promise((resolve) => (answer = () => resolve(undefined))));
    landRefreshFor(500);
    const setMills = startWithReading(1000);

    setMills(2000);
    setMills(3000);
    expect(summary.read).toHaveBeenCalledTimes(1);

    answer();
    await answered();
    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("starts the first load before the store has a reading", () => {
    startWithReading(undefined);

    expect(queries.created).toBeGreaterThan(0);
    expect(summary.read).not.toHaveBeenCalled();
  });

  it("asks Kit for no further query while it holds one", async () => {
    landRefreshFor(500);
    const setMills = startWithReading(1000);
    queries.created = 0;

    setMills(2000);
    changeRecord();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    store.currentGlucoseStatus({ mills: 2000, sgv: 120 });

    expect(summary.read).toHaveBeenCalled();
    expect(queries.created).toBe(0);
  });

  it("lets the query go when it ends", () => {
    startWithReading(1000);
    roots.splice(0).forEach((end) => end());
    queries.created = 0;

    store.currentGlucoseStatus({ mills: 1000, sgv: 120 });

    expect(queries.created).toBe(1);
  });

  it("reads again when the first load does not answer", async () => {
    startLoading();
    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("starts nothing for a viewer without realtime data", () => {
    startWithReading(1000, false);

    expect(queries.created).toBe(0);
    expect(summary.read).not.toHaveBeenCalled();
  });

  it("refreshes when the first load lands describing an older reading", () => {
    summary.ready = false;
    summary.loading = true;
    startWithReading(1000);

    summary.current = { current: { mills: 500, sgv: 120 } };
    summary.loading = false;
    summary.ready = true;
    flushSync();

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("does not refresh when the first load lands describing the reading", () => {
    summary.ready = false;
    summary.loading = true;
    startWithReading(1000);

    summary.current = { current: { mills: 1000, sgv: 120 } };
    summary.loading = false;
    summary.ready = true;
    flushSync();

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("retries on the next reading after the first load failed", () => {
    summary.ready = false;
    summary.loading = false;

    startWithReading(1000);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });
});

describe("keepSummaryFresh in a document that brought the summary", () => {
  const first = { current: { mills: 1000, sgv: 120 } };
  const second = { current: { mills: 2000, sgv: 130 } };

  const serverNow = () => Date.now() + 3_600_000;

  /** Starts as a hydrated page: the document's reading, and the summary that gave it. */
  function hydrate() {
    const answer = openReads();
    summary.current = { serverMills: serverNow(), ...first };
    showDocumentReading();
    roots.push($effect.root(() => store.keepSummaryFresh(source, () => true)));
    flushSync();
    expect(summary.read).toHaveBeenCalledTimes(1);
    vi.setSystemTime(Date.now() + 10);
    return answer;
  }

  function show(mills: number, sgv: number) {
    source.currentEntry = { mills, sgv };
    flushSync();
  }

  it("reads once when the summary answers a newer reading before the store has it", async () => {
    const answer = hydrate();

    await answer(serverNow(), second);
    show(2000, 130);
    await answered();

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("reads once when the store has the newer reading before the summary answers", async () => {
    const answer = hydrate();

    show(2000, 130);
    await answer(serverNow(), second);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("reads again when the answer is older than the store's reading", async () => {
    const answer = hydrate();

    show(2000, 130);
    await answer(serverNow(), first);

    expect(summary.read).toHaveBeenCalledTimes(2);
  });
});

describe("keepSummaryFresh with the store's copy of the document's reading", () => {
  const forIt = { current: { mills: 1000, sgv: 120, status: GlucoseStatus.High } };
  const forNext = { current: { mills: 2000, sgv: 250, status: GlucoseStatus.High } };

  it("keeps the status it came with while the summary describes a later reading", () => {
    startLoading();
    showDocumentReading();
    showStoreCopy();
    land(Date.now(), forNext);

    expect(store.currentGlucoseStatus(source.currentEntry)).toBe(GlucoseStatus.InRange);
  });

  it("reads again when a late answer for another reading replaces its own", async () => {
    const answer = openReads();
    startLoading();
    showDocumentReading();
    showStoreCopy();
    land(Date.now(), forIt);
    changeRecord();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);

    await answer(Date.now(), forNext);

    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("reads once when the summary that landed describes another reading", async () => {
    startLoading();
    showDocumentReading();
    land(Date.now(), forNext);
    expect(summary.read).not.toHaveBeenCalled();

    showStoreCopy();
    await answered();

    expect(summary.read).toHaveBeenCalledTimes(1);
  });
});

describe("keepSummaryFresh on a return to an earlier reading", () => {
  const a = { mills: 1000, sgv: 120 };
  const b = { mills: 1000, sgv: 250 };
  const forA = { current: { ...a, status: GlucoseStatus.InRange, delta: 2 } };
  const forB = { current: { ...b, status: GlucoseStatus.High, delta: 130 } };
  const show = (reading: typeof a) => {
    source.currentEntry = { ...reading };
    flushSync();
  };
  const shown = () => [store.currentGlucoseStatus(a), store.currentGlucoseChange(a)];

  /** Shows A with its answer, then B, then A again before B's answer. */
  function returnToA() {
    const answer = openReads();
    startLoading();
    land(Date.now(), forA);
    show(a);
    show(b);
    show(a);
    expect(summary.read).toHaveBeenCalledTimes(1);
    expect(shown()).toEqual([GlucoseStatus.InRange, 2]);
    return answer;
  }

  it("reads once more when the late answer is for the other reading", async () => {
    const answer = returnToA();

    vi.setSystemTime(Date.now() + 10);
    await answer(Date.now(), forB);
    expect(shown()).toEqual([undefined, null]);
    expect(summary.read).toHaveBeenCalledTimes(2);

    vi.setSystemTime(Date.now() + 10);
    await answer(Date.now(), forA);
    expect(shown()).toEqual([GlucoseStatus.InRange, 2]);
    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("starts no more reads when the next answer is for the other reading too", async () => {
    const answer = returnToA();

    for (let i = 0; i < 4; i++) {
      vi.setSystemTime(Date.now() + 10);
      await answer(Date.now(), forB);
    }

    expect(summary.read).toHaveBeenCalledTimes(2);
    expect(shown()).toEqual([undefined, null]);
  });

  it("reads once more for a burst of changes between the two", async () => {
    const answer = returnToA();
    for (let i = 0; i < 5; i++) {
      show(b);
      show(a);
    }

    vi.setSystemTime(Date.now() + 10);
    await answer(Date.now(), forB);
    vi.setSystemTime(Date.now() + 10);
    await answer(Date.now(), forA);

    expect(summary.read).toHaveBeenCalledTimes(2);
    expect(shown()).toEqual([GlucoseStatus.InRange, 2]);
  });
});

describe("keepSummaryFresh on other records", () => {
  beforeEach(() => landRefreshFor(1000));

  it("refreshes once for changes close together, though none is a reading", async () => {
    startWithReading(1000);

    changeRecord();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS / 2);
    changeRecord();
    expect(summary.read).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS / 2);
    expect(summary.read).toHaveBeenCalledTimes(1);

    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("covers a change with the refresh a reading starts right after it", async () => {
    const setMills = startWithReading(1000);

    changeRecord();
    setMills(2000);
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("refreshes nothing after it is torn down", async () => {
    startWithReading(1000);

    changeRecord();
    roots.pop()!();
    await vi.advanceTimersByTimeAsync(SUMMARY_MAX_AGE_MS + SUMMARY_CHECK_MS);

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("waits for the return to a hidden page", async () => {
    startWithReading(1000);
    setHidden(true);

    changeRecord();
    await vi.advanceTimersByTimeAsync(SUMMARY_MAX_AGE_MS + SUMMARY_CHECK_MS);
    expect(summary.read).not.toHaveBeenCalled();

    setHidden(false);
    await answered();
    expect(summary.read).toHaveBeenCalledTimes(1);
  });
});

describe("keepSummaryFresh with no event", () => {
  beforeEach(() => landRefreshFor(1000));

  it("refreshes a summary once it is 5 minutes old", async () => {
    startWithReading(1000);

    await vi.advanceTimersByTimeAsync(5 * 60_000 - 1);
    expect(summary.read).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("tries again at the next check after a refresh that failed", async () => {
    startWithReading(1000);
    summary.read.mockRejectedValueOnce(new Error("offline"));
    changeRecord();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);

    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
    expect(summary.read).toHaveBeenCalledTimes(2);

    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("tries again at the next check after a first load that failed", async () => {
    summary.ready = false;
    summary.current = undefined;
    startWithReading(undefined);

    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("refreshes once when a value stops holding, and not again for the same end", async () => {
    startLoading();
    const basal = { holdsUntilMills: Date.now() + 60_000 };
    land(Date.now(), { basal });

    await vi.advanceTimersByTimeAsync(60_000);
    expect(summary.read).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);

    land(Date.now(), { basal });
    await vi.advanceTimersByTimeAsync(2 * SUMMARY_CHECK_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("refreshes again when the refresh for an end came before it", async () => {
    const answer = openReads();
    startLoading();
    await vi.advanceTimersByTimeAsync(3000);
    const end = Date.now() + 60_000;
    const basal = { holdsUntilMills: end };
    land(Date.now(), { basal });

    // The slow first answer makes the server's clock look 3 seconds ahead.
    await vi.advanceTimersByTimeAsync(57_000 + CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);
    expect(Date.now()).toBeLessThan(end);
    await answer(Date.now(), { basal });

    await vi.advanceTimersByTimeAsync(end - Date.now() + CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(2);
  });

  it("refreshes once for a value that had stopped holding when its answer landed", async () => {
    const servedAt = Date.now();
    const basal = { holdsUntilMills: servedAt + 5000 };
    const answer = openReads();
    startLoading();
    vi.setSystemTime(servedAt + 10_000);
    land(servedAt, { basal });

    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);

    // The server serves an end in its own past.
    await answer(Date.now(), { basal });
    await vi.advanceTimersByTimeAsync(2 * SUMMARY_CHECK_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("does not refresh on a hidden page when a value stops holding", async () => {
    startLoading();
    land(Date.now(), { basal: { holdsUntilMills: Date.now() + 60_000 } });
    setHidden(true);

    await vi.advanceTimersByTimeAsync(60_000 + CHANGE_SETTLE_MS);

    expect(summary.read).not.toHaveBeenCalled();
  });

  it("gives up on a refresh that never answers, so the next one runs", async () => {
    const setMills = startWithReading(1000);
    summary.read.mockReturnValueOnce(new Promise(() => {}));

    setMills(2000);
    setMills(3000);
    await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS);

    expect(summary.read).toHaveBeenCalledTimes(2);
  });
});

describe("keptSummary and serverTime", () => {
  const MINUTE = 60_000;

  it("give the summary, and the server's time on a device whose clock is wrong", () => {
    const ahead = 120 * MINUTE;
    startLoading();
    land(Date.now() + ahead);

    expect(store.keptSummary()).toEqual(summary.current);
    expect(serverTime(Date.now())).toBe(Date.now() + ahead);
  });

  it("count the time an answer waited while the device slept as its age", () => {
    const servedAt = Date.now();
    startLoading();
    vi.setSystemTime(servedAt + 40 * MINUTE);
    land(servedAt);

    expect(serverTime(Date.now())).toBe(servedAt + 40 * MINUTE);
  });

  it("do not give an old summary a new age when the page's data changes", () => {
    const servedAt = Date.now();
    const page = $state({ data: { allowed: true } });
    startLoading(() => page.data.allowed);
    land(servedAt);

    vi.setSystemTime(servedAt + 20 * MINUTE);
    page.data = { allowed: true };
    flushSync();

    expect(serverTime(Date.now())).toBe(servedAt + 20 * MINUTE);
  });

  it("keep the newer summary when a read that was given up answers after a later one", async () => {
    const start = Date.now();
    startLoading();
    land(start);
    summary.read.mockImplementation(() => new Promise(() => {}));
    changeRecord();
    await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
    changeRecord();
    await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS);
    expect(summary.read).toHaveBeenCalledTimes(2);

    const newer = Date.now();
    land(newer);
    land(start + CHANGE_SETTLE_MS);

    expect(store.keptSummary()?.serverMills).toBe(newer);
    expect(serverTime(Date.now())).toBe(newer);
  });

  it("follow the server's clock again after it was set back and has caught up", async () => {
    const answer = openReads();
    const back = 30 * MINUTE;
    startLoading();
    land(Date.now());

    const read = async () => {
      changeRecord();
      await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
      await answer(Date.now() - back);
    };
    for (let i = 0; i < 3; i++) await read();
    vi.setSystemTime(Date.now() + back + MINUTE);
    await read();

    expect(store.keptSummary()?.serverMills).toBe(Date.now() - back);
    expect(serverTime(Date.now())).toBe(Date.now() - back);
  });

  it("leave a new reading its status while the server's clock is behind", async () => {
    const answer = openReads();
    startLoading();
    land(Date.now(), { current: { mills: 1000, sgv: 120, status: GlucoseStatus.InRange } });

    source.currentEntry = { mills: 2000, sgv: 250 };
    flushSync();
    await answer(Date.now() - 30 * MINUTE, {
      current: { mills: 2000, sgv: 250, status: GlucoseStatus.High },
    });

    expect(store.currentGlucoseStatus({ mills: 2000, sgv: 250 })).toBe(GlucoseStatus.High);
  });

  it("read an answer again rather than guess its age when nothing gives it", () => {
    openReads();
    summary.current = { serverMills: Date.now() };
    startWithReading(undefined);

    expect(store.keptSummary()).toBeUndefined();
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("asks for no summary for a viewer it is off for", () => {
    startWithReading(1000, false);

    expect(store.keptSummary()).toBeUndefined();
    expect(queries.created).toBe(0);
  });
});

describe("keepSummaryFresh with a primary CGM", () => {
  const PRIMARY = { mills: 1000, sgv: 66 };

  function arrive(readings: string) {
    source.newestReadings = readings;
    flushSync();
  }

  it("holds the summary's reading by the server's clock, and reads when its time is over", async () => {
    startLoading();
    const servedAt = Date.now() + 3_600_000;
    land(servedAt, { current: PRIMARY, currentHoldsUntilMills: servedAt + 60_000 });
    expect(source.heldReading).toMatchObject({ ...PRIMARY, heldUntil: servedAt + 60_000 });
    summary.read.mockClear();

    await vi.advanceTimersByTimeAsync(59_000);
    expect(summary.read).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(1_000 + CHANGE_SETTLE_MS);
    expect(summary.read).toHaveBeenCalledTimes(1);
  });

  it("holds nothing once the server no longer does", () => {
    startLoading();
    const servedAt = Date.now();
    land(servedAt, { current: PRIMARY, currentHoldsUntilMills: servedAt + 60_000 });

    vi.setSystemTime(servedAt + 10);
    land(servedAt + 10, { current: { mills: 2000, sgv: 84 } });

    expect(source.heldReading).toBeNull();
  });

  it.each([
    ["it sends", { currentHoldsUntilMills: Date.now() + 86_400_000 }],
    ["it does not send", { primaryCgm: { state: PrimaryCgmState.NotSending } }],
  ])(
    "reads for each arrival while %s, since only the server knows which is current",
    (_name, over) => {
      startLoading();
      land(Date.now(), { current: PRIMARY, ...over });
      summary.read.mockClear();

      arrive("2000:84,1000:66");
      expect(summary.read).toHaveBeenCalledTimes(1);
    }
  );

  it("leaves arrivals alone with no primary", () => {
    startLoading();
    land(Date.now(), { current: PRIMARY });
    summary.read.mockClear();

    arrive("2000:84,1000:66");

    expect(summary.read).not.toHaveBeenCalled();
  });
});
