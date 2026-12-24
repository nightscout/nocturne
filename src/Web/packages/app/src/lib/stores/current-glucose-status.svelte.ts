import { untrack } from "svelte";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import { readSummary } from "#lib/api/summary-read.remote.js";
import type { GlucoseStatus, SensorRangeSide, V4SummaryResponse } from "@nocturne/api-client";
import { isReadingStale, staleAfterMs } from "@nocturne/ui/glucose";
import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
import { singleFlightWithRerun } from "#lib/utils/single-flight.js";
import { rangeSideOf } from "#lib/utils/shown-glucose.svelte.js";
import {
  heldReadingOf,
  readingKey,
  type FirstReading,
  type ReadingIdentity,
  type ServedReading,
} from "./first-reading";

/** Longest a superseded reading stays on screen while the summary catches up. */
export const PAIR_HOLD_MS = 5000;

/** How long record changes are gathered into one summary read, counted from the first. */
export const CHANGE_SETTLE_MS = 1000;
/** How often a visible page checks whether the summary is due a read that no event asked for. */
export const SUMMARY_CHECK_MS = 60_000;
/** The age at which a summary is read again with no event. */
export const SUMMARY_MAX_AGE_MS = 5 * 60_000;
/** After this long a read counts as failed, so one that never answers does not block the next. */
export const SUMMARY_DEADLINE_MS = 30_000;

type Reading = ReadingIdentity | null | undefined;

/**
 * The query {@link keepSummaryFresh} holds while it runs. Kit drops a query and its answer once
 * every object `getSummary()` returned for it is garbage collected, and a call made while its
 * request is open then asks again.
 */
let heldQuery: ReturnType<typeof getSummary> | undefined;

function summaryQuery(): ReturnType<typeof getSummary> {
  return heldQuery ?? getSummary();
}

/**
 * The summary's reading, when it is `reading` and not an earlier one or an earlier value of it. The
 * query shows whichever answer arrived last, which can be an older one than is held.
 */
function answeredReading(reading: Reading) {
  const key = readingKey(reading);
  if (!key) return undefined;
  const answers = [summaryQuery().current, held];
  return answers.map((answer) => answer?.current).find((it) => readingKey(it) === key);
}

/**
 * What the server said of `reading`: the summary, or else the document that brought the reading. A
 * server's query holds no `current`, so there it is always the document.
 */
function servedReading(reading: Reading) {
  return answeredReading(reading) ?? reading?.served;
}

/** Newest reading whose summary refresh failed; its predecessor is no longer held. */
let failedRefreshKey = $state<string | undefined>();

/** Whether {@link keepSummaryFresh} runs, so a viewer it is off for asks for no summary. */
let kept = $state(false);

/** The newest summary answered, by the server's clock. */
let held = $state.raw<V4SummaryResponse | undefined>();

/**
 * How far the server's clock is ahead of this device's, as of {@link held}. It is taken from when
 * the summary was asked for, so it is never too small: a slow answer makes its values expire early,
 * and an answer read late does not make them look new. Undefined before the first answer.
 */
let serverAheadMs = $state<number | undefined>();

/**
 * When the first load was asked for. No request of the query is older, so this dates the first of
 * its answers, whichever request that is for. Later ones show no time of their own.
 */
let firstAsk: number | undefined;

/** The summary {@link keepSummaryFresh} keeps, undefined before its first answer. */
export function keptSummary(): V4SummaryResponse | undefined {
  return kept ? held : undefined;
}

/** `now` by this device's clock as the server's clock shows it. */
export function serverTime(now: number): number {
  return now + (serverAheadMs ?? 0);
}

/**
 * Holds an answer asked for at `asked` or later, unless it is the one held or an older one. False
 * when that time is not known and no earlier answer gave the clocks' difference.
 */
function hold(answer: V4SummaryResponse, asked: number | undefined): boolean {
  const servedAt = answer.serverMills;
  if (!servedAt || servedAt <= (held?.serverMills ?? 0)) return true;

  // Each is the most the difference can be, unless a clock was set since it was taken.
  const least = servedAt - Date.now();
  const most = [serverAheadMs, asked === undefined ? undefined : servedAt - asked]
    .filter((ahead) => ahead !== undefined)
    .filter((ahead) => ahead >= least);
  if (most.length === 0) return false;

  serverAheadMs = Math.min(...most);
  held = answer;
  return true;
}

/** When the first of the summary's values stops holding, by the server's clock. */
function firstHoldEnd(summary: V4SummaryResponse): number | undefined {
  const { iobDetail, cobDetail, basal, currentHoldsUntilMills } = summary;
  const ends = [iobDetail, cobDetail, basal]
    .map((served) => served?.holdsUntilMills)
    .concat(currentHoldsUntilMills)
    .filter((end) => end != null);
  return ends.length > 0 ? Math.min(...ends) : undefined;
}

async function readAndShow(): Promise<void> {
  const asked = Date.now();
  const answer = readSummary().then((summary) => {
    if (!kept) return;
    hold(summary, asked);
    summaryQuery().set(summary);
  });
  let timer: ReturnType<typeof setTimeout> | undefined;
  const deadline = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error("summary deadline")), SUMMARY_DEADLINE_MS);
  });
  try {
    await Promise.race([answer, deadline]);
  } finally {
    clearTimeout(timer);
  }
}

interface SummaryTriggers {
  readonly currentEntry: Reading;
  /** The document's reading, which is the current one until the store has its own. */
  readonly firstReading: Reading;
  /** Changes when a record the summary is computed from may have changed. */
  readonly statusRevision: number;
  /** Changes when a reading arrives among the newest, one older than the current reading included. */
  readonly newestReadings: string;
  /** Written here: the reading the server holds as the current one, null when that is the newest. */
  heldReading: FirstReading | null;
}

/**
 * Keeps the shared summary, which the current reading's status and the status pills show, in step
 * with the realtime store. Call exactly once, from the layout that creates the store.
 *
 * A new or corrected reading reads it at once, and so does an answer for another reading that
 * replaces the one for the current reading. Changes of other records are gathered for
 * {@link CHANGE_SETTLE_MS} first. A return to the page reads it, and so does the check that runs
 * while the page is visible, when the latest read failed, the first load has not answered within
 * {@link SUMMARY_DEADLINE_MS}, or the summary is older than {@link SUMMARY_MAX_AGE_MS}. The end of
 * the first value's hold reads it too. One read is waited for at a time, for at most
 * {@link SUMMARY_DEADLINE_MS}. One given up can still answer, and replaces only an older summary.
 *
 * With a primary CGM the server alone says which reading is current, so the summary's reading is
 * held in the store for as long as the server said, and every reading that arrives reads the
 * summary.
 *
 * While `enabled`, the first load starts straight away rather than once the store has a reading, so
 * it runs alongside the store's own initial load instead of a round-trip after it.
 */
export function keepSummaryFresh(source: SummaryTriggers, enabled: () => boolean): void {
  // A new `enabled` answer of the same value, as any layout data gives, restarts nothing.
  const on = $derived(enabled());
  let askedAt = Date.now();
  let firstLoadAsk: number | undefined = askedAt;
  let failed = false;
  let firstLoadFailed = false;
  let settling: ReturnType<typeof setTimeout> | undefined;
  let seenRevision: number | undefined;
  let seenReadings: string | undefined;
  // Whether the read that gives the document's summary a date, this page's first load, is open.
  let datingFirst = $state(false);
  let servedKey: string | undefined;

  // Its status came with the document, and the first load, already asked for, is what confirms it.
  const isDocumentReading = (reading: Reading) => !!reading && reading === source.firstReading;

  const read = singleFlightWithRerun(async () => {
    // One that waited for the read before it can start after the store is no longer kept.
    if (!kept) return;
    const key = readingKey(source.currentEntry);
    askedAt = Date.now();
    failed = false;
    try {
      await readAndShow();
    } catch {
      // The values shown stay until they no longer hold; the next check reads again.
      failed = true;
      failedRefreshKey = key;
    } finally {
      datingFirst = false;
    }
  });

  function readNow() {
    clearTimeout(settling);
    settling = undefined;
    void untrack(read);
  }

  function readWhenDue() {
    const old = Math.abs(Date.now() - askedAt) >= SUMMARY_MAX_AGE_MS;
    const firstLate =
      firstLoadAsk !== undefined && Date.now() - firstLoadAsk >= SUMMARY_DEADLINE_MS;
    if (failed || firstLoadFailed || firstLate || old) readNow();
  }

  $effect(() => {
    if (!on) {
      firstLoadAsk = undefined;
      return;
    }
    heldQuery = getSummary();
    firstLoadAsk ??= Date.now();
    // A summary already here was asked for at a time nobody noted.
    if (!untrack(() => summaryQuery().ready)) firstAsk ??= firstLoadAsk;
    kept = true;
    return () => {
      kept = false;
      held = undefined;
      heldQuery = undefined;
    };
  });

  $effect(() => {
    if (!on) return;
    const summary = summaryQuery();
    const { current } = summary;
    firstLoadFailed = !summary.ready && !summary.loading;
    untrack(() => {
      const dated = !current || hold(current, serverAheadMs === undefined ? firstAsk : undefined);
      if (summary.ready || firstLoadFailed) firstLoadAsk = undefined;
      if (!dated) {
        datingFirst = true;
        readNow();
      }
    });
  });

  $effect(() => {
    if (!on || !held) return;
    const end = firstHoldEnd(held);
    // A server that has answered after this end has nothing newer. One that answered before it is
    // asked again: `serverTime` can run ahead, so the read can come too early.
    if (end === undefined || (held.serverMills ?? 0) > end) return;
    const left = Math.max(end - untrack(() => serverTime(Date.now())), 0);
    const timer = setTimeout(() => {
      // A return to the page reads the summary.
      if (!document.hidden) readNow();
    }, left + CHANGE_SETTLE_MS);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    if (!on) return;
    const key = readingKey(source.currentEntry);
    const summary = untrack(() => summaryQuery());
    // Tracked so the effect runs once more when the first load lands: started before the
    // store had a reading, it may describe an older one than the store now shows.
    const dating = datingFirst;
    const firstLoadSettled = summary.ready;
    if (!key) return;
    untrack(() => {
      // The first load reads the newest reading when it lands; refreshing it now would be a
      // second request. A later refresh in flight may predate this reading, so it does not count.
      const firstLoadInFlight = dating || (!firstLoadSettled && summary.loading);
      const reading = source.currentEntry;
      if (firstLoadInFlight || isDocumentReading(reading) || answeredReading(reading)) return;
      readNow();
    });
  });

  // The answer to a read for another reading can replace the one that describes this reading, after
  // a return to it that needed no read. The key is dropped with the read it starts, so an answer
  // that describes another reading again starts no more.
  $effect(() => {
    const reading = on ? source.currentEntry : undefined;
    const key = readingKey(reading);
    if (isDocumentReading(reading)) {
      servedKey = undefined;
      return;
    }
    if (answeredReading(reading)) {
      servedKey = key;
      return;
    }
    const lost = key !== undefined && key === servedKey;
    servedKey = undefined;
    if (lost) readNow();
  });

  $effect(() => {
    if (!on) {
      source.heldReading = null;
      return;
    }
    if (!held) return;
    const until = held.currentHoldsUntilMills;
    const left = until == null ? 0 : until - untrack(() => serverTime(Date.now()));
    source.heldReading = left > 0 ? heldReadingOf(held) : null;
    if (left <= 0) return;
    const timer = setTimeout(() => {
      source.heldReading = null;
    }, left);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    if (!on) return;
    const newest = source.newestReadings;
    const arrived = seenReadings !== undefined && newest !== seenReadings;
    seenReadings = newest;
    const hasPrimary = untrack(() => held?.currentHoldsUntilMills != null || !!held?.primaryCgm);
    if (arrived && hasPrimary) readNow();
  });

  $effect(() => {
    if (!on) return;
    const revision = source.statusRevision;
    const changed = seenRevision !== undefined && revision !== seenRevision;
    seenRevision = revision;
    if (!changed) return;
    settling ??= setTimeout(() => {
      settling = undefined;
      // A return to the page reads the summary.
      if (!document.hidden) readNow();
    }, CHANGE_SETTLE_MS);
  });

  $effect(() => () => clearTimeout(settling));

  refreshOnVisible(readNow, undefined, () => on);
  refreshOnVisible(readWhenDue, SUMMARY_CHECK_MS, () => on);
}

/**
 * The server's status for `reading`. Undefined while the summary still describes another reading,
 * or this one before a correction, so a new value never wears the previous one's colour.
 */
export function currentGlucoseStatus(reading: Reading): GlucoseStatus | undefined {
  return servedReading(reading)?.status;
}

/**
 * The server's change for `reading`, in mg/dL over 5 minutes. Null while the summary still
 * describes another reading, or this one before a correction, and when the server has none to
 * give.
 */
export function currentGlucoseChange(reading: Reading): number | null {
  return servedReading(reading)?.delta ?? null;
}

/** What the server says of a reading, for a source built over the realtime store. */
export const summaryReads = {
  statusOf: currentGlucoseStatus,
  changeOf: currentGlucoseChange,
};

interface ReadingAgeSource {
  readonly currentEntry:
    | { readonly mills?: number; readonly served?: ServedReading }
    | null
    | undefined;
  readonly lastUpdated: number | null;
  readonly now: number;
}

/**
 * Whether the store's newest reading is too old to show as current. True for an absent store and
 * for a reading with no time, and false with no reading, since there is none to be old.
 */
export function isCurrentReadingStale(store: ReadingAgeSource | null | undefined): boolean {
  if (!store) return true;
  if (store.lastUpdated === null) return !!store.currentEntry;
  // With no reading there is nothing the summary could describe, so it is not asked for.
  const served = store.currentEntry?.mills
    ? (summaryQuery().current?.staleAfterMills ?? store.currentEntry.served?.staleAfterMills)
    : undefined;
  return isReadingStale(store.lastUpdated, store.now, served);
}

export interface DisplayedGlucose {
  readonly mills: number | undefined;
  readonly currentBG: number;
  /**
   * The reading's value in mg/dL. Null when there is no reading, or when the newest reading has no
   * value (stored as 0, as a legacy `sgv` entry without one is), so a surface shows no reading
   * rather than a reading of 0.
   */
  readonly value: number | null;
  /** The side of the sensor's range glucose was past, so {@link value} is a stand-in. */
  readonly outsideSensorRange: SensorRangeSide | undefined;
  readonly bgDelta: number | null;
  readonly direction: string;
  readonly status: GlucoseStatus | undefined;
  /**
   * Whether the latest read of the readings failed and nothing has answered it since, so a surface
   * with no value says the readings did not load rather than that there is no reading.
   */
  readonly readFailed: boolean;
  /** Whether the viewer may not read the readings, so a surface with no value says that. */
  readonly readRefused: boolean;
}

interface GlucoseSource {
  readonly currentEntry: Reading;
  readonly currentBG: number;
  readonly direction: string;
  readFailed(list: "glucose"): boolean;
  readRefused(list: "glucose"): boolean;
}

/**
 * A reading's value, trend and server status as one unit, so a tile never shows a new number in
 * another reading's colour. While the summary refresh for a newer reading, or for a corrected value
 * of this one, is in flight the reading displayed just before it stays up, for at most
 * {@link PAIR_HOLD_MS} (a hidden tab throttles the timer, so the wall clock is re-checked on
 * visibilitychange and focus). A hold that expires or whose refresh fails discards the pair for
 * good, so an older reading can never come back after the tile has moved on. Accepts an absent
 * store. Call during component initialisation.
 */
export function displayedGlucose(store: GlucoseSource | null | undefined): DisplayedGlucose {
  let lastPaired = $state.raw<
    Omit<DisplayedGlucose, "status" | "value" | "readFailed" | "readRefused"> & {
      key: string;
      mills: number;
      status: GlucoseStatus;
    }
  >();
  let holdExpiredFor = $state<string | undefined>();
  let arrived: Reading;
  let previousKey: string | undefined;
  let arrivedAt = 0;

  function expireIfElapsed() {
    if (
      arrived &&
      Date.now() - arrivedAt >= PAIR_HOLD_MS &&
      currentGlucoseStatus(arrived) === undefined
    ) {
      lastPaired = undefined;
      holdExpiredFor = readingKey(arrived);
    }
  }

  // A hidden tab throttles the timer below, so the wall clock is re-checked when the tab returns.
  $effect(() => {
    const recheck = () => {
      if (document.visibilityState !== "hidden") expireIfElapsed();
    };
    document.addEventListener("visibilitychange", recheck);
    window.addEventListener("focus", recheck);
    return () => {
      document.removeEventListener("visibilitychange", recheck);
      window.removeEventListener("focus", recheck);
    };
  });

  $effect(() => {
    const reading = store?.currentEntry;
    const key = readingKey(reading);
    if (!reading?.mills || !key) return;
    const arrivedKey = readingKey(arrived);
    if (key !== arrivedKey) {
      previousKey = arrivedKey;
      arrived = reading;
      arrivedAt = Date.now();
    }
    const status = currentGlucoseStatus(reading);
    if (status !== undefined) {
      if (failedRefreshKey === key) failedRefreshKey = undefined;
      lastPaired = {
        key,
        mills: reading.mills,
        currentBG: store!.currentBG,
        outsideSensorRange: rangeSideOf(reading.outsideSensorRange),
        bgDelta: currentGlucoseChange(reading),
        direction: store!.direction,
        status,
      };
      return;
    }
    if (failedRefreshKey === key) {
      lastPaired = undefined;
      return;
    }
    const remaining = Math.max(0, PAIR_HOLD_MS - (Date.now() - arrivedAt));
    const timer = setTimeout(() => {
      lastPaired = undefined;
      holdExpiredFor = key;
    }, remaining);
    return () => clearTimeout(timer);
  });

  // Reads tracked state only, so every derived sees value and status flip together at expiry.
  function held() {
    const reading = store?.currentEntry;
    const key = readingKey(reading);
    if (!reading?.mills || !lastPaired || lastPaired.key === key) return undefined;
    // Until the effect has seen this reading, the last one it saw is the predecessor.
    const arrivedKey = readingKey(arrived);
    const previous = key === arrivedKey ? previousKey : arrivedKey;
    if (lastPaired.key !== previous) return undefined;
    if (currentGlucoseStatus(reading) !== undefined) return undefined;
    if (holdExpiredFor === key || failedRefreshKey === key) return undefined;
    const gap = reading.mills - lastPaired.mills;
    if (gap < 0 || gap > staleAfterMs(summaryQuery().current?.staleAfterMills)) return undefined;
    return lastPaired;
  }

  return {
    get mills() {
      return held()?.mills ?? store?.currentEntry?.mills;
    },
    get currentBG() {
      return held()?.currentBG ?? store?.currentBG ?? 0;
    },
    get value() {
      const mgdl = this.currentBG;
      return mgdl > 0 ? mgdl : null;
    },
    get outsideSensorRange() {
      const pair = held();
      return pair ? pair.outsideSensorRange : rangeSideOf(store?.currentEntry?.outsideSensorRange);
    },
    get bgDelta() {
      const pair = held();
      return pair ? pair.bgDelta : currentGlucoseChange(store?.currentEntry);
    },
    get direction() {
      return held()?.direction ?? store?.direction ?? "";
    },
    get status() {
      return held()?.status ?? currentGlucoseStatus(store?.currentEntry);
    },
    // Stryker disable next-line BlockStatement: only browser tests mount displayedGlucose; displayed-glucose.svelte.test.ts "says the readings did not load while the store's glucose read is failed" fails on it
    get readFailed() {
      // Stryker disable next-line LogicalOperator,OptionalChaining,StringLiteral,BooleanLiteral: only browser tests mount displayedGlucose; the two readFailed tests in displayed-glucose.svelte.test.ts fail on each
      return store?.readFailed("glucose") ?? false;
    },
    // Stryker disable next-line BlockStatement: only browser tests mount displayedGlucose; displayed-glucose.svelte.test.ts "says the viewer may not read the readings while the store's glucose read is refused" fails on it
    get readRefused() {
      // Stryker disable next-line LogicalOperator,OptionalChaining,StringLiteral,BooleanLiteral: only browser tests mount displayedGlucose; the two readRefused tests in displayed-glucose.svelte.test.ts fail on each
      return store?.readRefused("glucose") ?? false;
    },
  };
}
