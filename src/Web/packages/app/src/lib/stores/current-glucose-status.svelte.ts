import { untrack } from "svelte";
import type { MissingTherapySetting } from "@nocturne/charts";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import type { GlucoseStatus, V4BasalInjectionStatus } from "@nocturne/api-client";
import { isReadingStale, staleAfterMs } from "@nocturne/ui/glucose";

/** Longest a superseded reading stays on screen while the summary catches up. */
export const PAIR_HOLD_MS = 5000;

/** What tells one reading from another in the store: a corrected reading keeps its time. */
export interface ReadingIdentity {
  readonly mills?: number;
  readonly sgv?: number | null;
  readonly mgdl?: number | null;
}

type Reading = ReadingIdentity | null | undefined;

/**
 * The reading's time and value as one key, undefined with no reading. The store's entry and the
 * summary's `sgv` both carry the stored mg/dL number unrounded, so they compare exactly.
 */
function readingKey(reading: Reading): string | undefined {
  return reading?.mills ? `${reading.mills}:${reading.sgv ?? reading.mgdl ?? 0}` : undefined;
}

/** The summary's reading, when it is `reading` and not an earlier one or an earlier value of it. */
function servedReading(reading: Reading) {
  const key = readingKey(reading);
  if (!key) return undefined;
  const current = getSummary().current?.current;
  return readingKey(current) === key ? current : undefined;
}

/** Newest reading whose summary refresh failed; its predecessor is no longer held. */
let failedRefreshKey = $state<string | undefined>();

/**
 * Re-reads the shared summary once per new or corrected reading, so its server classification
 * follows the realtime store's newest entry. Call exactly once, from the layout that creates the
 * store: every reader of {@link currentGlucoseStatus} sees the refreshed query.
 *
 * While `enabled`, the first load starts straight away rather than once the store has a reading, so
 * it runs alongside the store's own initial load instead of a round-trip after it.
 */
export function refreshSummaryOnNewReading(
  currentReading: () => Reading,
  enabled: () => boolean
): void {
  $effect(() => {
    if (!enabled()) return;
    const key = readingKey(currentReading());
    const summary = untrack(() => getSummary());
    // Tracked so the effect runs once more when the first load lands: started before the
    // store had a reading, it may describe an older one than the store now shows.
    const firstLoadSettled = summary.ready;
    if (!key) return;
    untrack(() => {
      // The first load reads the newest reading when it lands; refreshing it now would be a
      // second request. A later refresh in flight may predate this reading, so it does not count.
      const firstLoadInFlight = !firstLoadSettled && summary.loading;
      if (firstLoadInFlight || readingKey(summary.current?.current) === key) return;
      // The tile falls back to neutral until a later reading retries; there is nothing to report.
      summary.refresh().catch(() => {
        failedRefreshKey = key;
      });
    });
  });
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
  readonly currentEntry: { readonly mills?: number } | null | undefined;
  readonly lastUpdated: number;
  readonly now: number;
}

/** Whether the store's newest reading is too old to show as current. True for an absent store. */
export function isCurrentReadingStale(store: ReadingAgeSource | null | undefined): boolean {
  if (!store) return true;
  // With no reading there is nothing the summary could describe, so it is not asked for.
  const served = store.currentEntry?.mills ? getSummary().current?.staleAfterMills : undefined;
  return isReadingStale(store.lastUpdated, store.now, served);
}

/**
 * The IOB the server calculated from treatments, as of the summary's last refresh (once per new
 * reading). Undefined when the server has no IOB to report (none in the window, a failed
 * calculation, or redacted), so a 0 here is a real zero. Callers still check the treatments scope
 * before showing it.
 */
export function calculatedIob(): number | undefined {
  const summary = getSummary().current;
  return summary?.iobKnown ? summary.iob : undefined;
}

/**
 * Whether the server has no IOB because no insulin action time is set, as of the summary's last
 * refresh. Callers still check the treatments scope before showing it.
 */
export function noInsulinActionTime(): boolean {
  return getSummary().current?.noInsulinActionTime === true;
}

/**
 * The settings whose absence leaves the server with no COB, as of the summary's last refresh.
 * Callers still check the treatments scope before showing them.
 */
export function cobMissingSettings(): readonly MissingTherapySetting[] {
  return getSummary().current?.cobMissingSettings ?? [];
}

/**
 * The COB the server calculated from treatments, as of the summary's last refresh (once per new
 * reading). Undefined when the server has no COB to report (a failed calculation or redacted), so a
 * 0 here is a real zero. Callers still check the treatments scope before showing it.
 */
export function calculatedCob(): number | undefined {
  const summary = getSummary().current;
  return summary?.cobKnown ? summary.cob : undefined;
}

/**
 * The last long-acting dose the server read for a tenant on multiple daily injections, as of the
 * summary's last refresh. The summary drops a redacted dose, so callers check the treatments scope
 * before showing it.
 */
export function calculatedBasalInjection(): V4BasalInjectionStatus | undefined {
  return getSummary().current?.basalInjection;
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
  readonly bgDelta: number | null;
  readonly direction: string;
  readonly status: GlucoseStatus | undefined;
  /**
   * Whether the latest read of the readings failed and nothing has answered it since, so a surface
   * with no value says the readings did not load rather than that there is no reading.
   */
  readonly readFailed: boolean;
}

interface GlucoseSource {
  readonly currentEntry: Reading;
  readonly currentBG: number;
  readonly direction: string;
  readFailed(list: "glucose"): boolean;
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
    Omit<DisplayedGlucose, "status" | "value" | "readFailed"> & {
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
    if (gap < 0 || gap > staleAfterMs(getSummary().current?.staleAfterMills)) return undefined;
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
  };
}
