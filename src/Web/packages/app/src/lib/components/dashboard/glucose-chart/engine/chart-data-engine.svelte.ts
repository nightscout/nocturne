import { untrack } from "svelte";
import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { getChartData } from "#lib/api/chart-data.remote.js";
import { remoteErrorMessage } from "#lib/api/remote-error.js";
import { chartReadError } from "./chart-read-error.svelte.js";
import { predictionsUnavailable } from "#lib/api/predictions-messages.svelte.js";
import {
  getPredictions,
  getPredictionStatus,
  type PredictionData,
} from "#lib/api/predictions.remote.js";
import {
  predictionMinutes,
  predictionEnabled,
  glucoseChartLookback,
  GLUCOSE_CHART_FETCH_HOURS,
} from "#lib/stores/appearance-store.svelte.js";
import { resolveChartThresholds } from "@nocturne/charts/core";
import type { ChartRead } from "#lib/utils/chart-read.js";
import { stableBy } from "#lib/utils/stable-by.js";
import { chartWindow, FIVE_MINUTES_MS } from "./chart-window";
import { mergeRealtimeGlucose } from "./merge-glucose";
import {
  createChartDataView,
  type ChartDataView,
  type PredictionAvailability,
} from "@nocturne/charts";
import { fresh } from "#lib/api/fresh-query.js";
import type { Read } from "#lib/hooks/report-range-read.js";

// ===== Options & Interfaces =====

export interface ChartDataEngineOptions {
  /**
   * Pass as a getter (`get dateRange() { … }`) wherever this can change while the engine lives:
   * read into a plain object literal it is captured once, and the engine goes on fetching and
   * drawing the window it was constructed with. A consumer that instead re-creates the engine per
   * window — `{#key}` around an `{@const}` — may pass the value directly.
   */
  dateRange?: { from: Date | string; to: Date | string };
  focusHours?: number;
  /**
   * The last {@link GLUCOSE_CHART_FETCH_HOURS} hours, read with the page, or all of `dateRange`
   * when one is named. Nothing is read in its place.
   */
  initialChartData?: ChartRead | null;
  /** Reads a window in place of `getChartData`, for a page whose document may bring its answer. */
  readChartData?: (window: ReturnType<typeof chartWindow>) => Read<ChartRead>;
  /** Whether `initialChartData` is still on its way, so the engine waits for it and reads nothing. */
  initialDataPending?: boolean;
  externalPredictionData?: PredictionData | null;
  enablePredictions?: boolean;
  /**
   * Whether the prediction service can forecast, as the server found when it rendered the page. The
   * chart starts from it instead of "unknown", so its window does not widen for the forecast after
   * the first draw; the client's own status check still runs and has the last word.
   */
  initialPredictionsAvailable?: boolean | null;
  /**
   * How wide a window the consumer draws, and so how far the realtime merge may reach. `"buffer"`
   * is `fullDataRange` — `dateRange` when one was named, the 48-hour buffer otherwise — which is
   * what `fullXDomain` spans and therefore what anything rendering the mini overview needs, however
   * it was fed. `"display"` is the visible window alone, for a consumer that renders nothing wider:
   * the sidebar sparkline.
   *
   * Defaults to `"buffer"`: over-reaching costs points a chart declines to draw, where
   * under-reaching silently drops points it is drawing.
   */
  dataWindow?: "buffer" | "display";
  /**
   * Where glucose comes from. `"chart-data"` fetches the chart-data window and merges the realtime
   * store's readings into it. `"realtime"` never fetches: it draws the store's readings, with the
   * thresholds the store holds, and still honours `initialChartData` if given.
   *
   * Defaults to `"chart-data"`.
   */
  glucoseSource?: "chart-data" | "realtime";
  /** Fired once when the read first finishes, with data or with an error. */
  onSettled?: () => void;
}

const MIN_REFRESH_HOURS = 6;
const RECENT_REFRESH_DEBOUNCE_MS = 2000;
const RECENT_REFRESH_FALLBACK_MS = FIVE_MINUTES_MS;

function fingerprint(rows: readonly { id?: string; _id?: string }[]): string {
  const first = rows[0];
  const last = rows[rows.length - 1];
  return `${rows.length}:${first?.id ?? first?._id ?? ""}:${last?.id ?? last?._id ?? ""}`;
}

// ===== Date helpers =====
// Outside the factory: svelte/prefer-svelte-reactivity reports every Date built
// inside an exported function, and none of these is ever mutated.

function toDate(date: Date | string | undefined): Date {
  if (!date) return new Date();
  return date instanceof Date ? date : new Date(date);
}

function hoursEndingAt(endMs: number, hours: number): { from: Date; to: Date } {
  return {
    from: new Date(endMs - hours * 60 * 60 * 1000),
    to: new Date(endMs),
  };
}

function shiftDate(date: Date, ms: number): Date {
  return new Date(date.getTime() + ms);
}

// ===== Factory =====

export function createChartDataEngine(options: ChartDataEngineOptions): ChartDataView {
  const realtimeStore = getRealtimeStore();
  const isBrowser = typeof window !== "undefined";
  const realtimeOnly = $derived(options.glucoseSource === "realtime");

  // ---- Mutable state ----
  // `$state.raw`, not `$state`: serverChartData holds large arrays of glucose
  // points, markers, and spans that are only ever reassigned wholesale (never
  // deep-mutated). Deep-proxying them makes every $derived scan register a
  // per-element dependency, turning reaction-graph reconciliation O(N^2). The
  // realtime store uses `.raw` on its arrays for the same reason.
  // svelte-ignore state_referenced_locally
  let serverChartData = $state.raw<ChartRead | null>(options.initialChartData ?? null);
  // `.raw` for the same reason as serverChartData: prediction series are
  // reassigned wholesale, never deep-mutated.
  let predictionData = $state.raw<PredictionData | null>(null);
  let predictionError = $state<string | null>(null);
  let chartDataError = $state<string | null>(null);
  let predictionServiceStatus = $state<PredictionAvailability>(
    options.initialPredictionsAvailable == null
      ? "unknown"
      : options.initialPredictionsAvailable
        ? "available"
        : "unavailable"
  );
  const predictionServiceAvailable = $derived(predictionServiceStatus === "available");

  // ---- Time ranges ----
  const nowMinute = $derived(Math.floor(realtimeStore.now / 60000) * 60000);

  const lookbackHours = $derived(options.focusHours ?? glucoseChartLookback.current);

  const hasExternalPredictions = $derived(options.externalPredictionData !== undefined);

  const predictionAvailability = $derived<PredictionAvailability>(
    !(options.enablePredictions ?? true)
      ? "unavailable"
      : hasExternalPredictions
        ? "available"
        : predictionServiceStatus
  );

  const effectiveShowPredictions = $derived(
    (options.enablePredictions ?? true) && (predictionServiceAvailable || hasExternalPredictions)
  );

  const fullDataRange = $derived(
    options.dateRange
      ? {
          from: toDate(options.dateRange.from),
          to: toDate(options.dateRange.to),
        }
      : hoursEndingAt(nowMinute, GLUCOSE_CHART_FETCH_HOURS)
  );

  const displayDateRange = $derived(
    options.dateRange
      ? {
          from: toDate(options.dateRange.from),
          to: toDate(options.dateRange.to),
        }
      : hoursEndingAt(nowMinute, lookbackHours)
  );

  const displayDateRangeWithPredictions = $derived({
    from: displayDateRange.from,
    to: effectiveShowPredictions
      ? shiftDate(displayDateRange.to, predictionMinutes.current * 60 * 1000)
      : displayDateRange.to,
  });

  const predictionHours = $derived(predictionMinutes.current / 60);

  const fullXDomain = $derived({
    from: fullDataRange.from,
    to:
      effectiveShowPredictions && predictionData
        ? shiftDate(fullDataRange.to, predictionHours * 60 * 60 * 1000)
        : fullDataRange.to,
  });

  // ---- Data range ----
  // How far the realtime merge may reach: the window the consumer draws, per
  // `dataWindow`. The realtime store holds the last day's readings, at most 1000, so merging
  // over `fullDataRange` for a consumer that draws only the visible window hands
  // its chart points it will never render.
  const dataRange = $derived(options.dataWindow === "display" ? displayDateRange : fullDataRange);

  // ---- Stable fetch range ----
  // Fetch only the visible window when no dateRange is configured. The rest of the
  // 48-hour `fullDataRange` is drawn only by the overview, which shows glucose alone, and
  // the realtime store's readings fill it.
  // Primitive deriveds, so the range object below is rebuilt only when a
  // rounded bound moves: `displayDateRange` is a fresh object every minute.
  const fetchRange = $derived(options.dateRange ? fullDataRange : displayDateRange);
  const fetchStart = $derived(chartWindow(fetchRange).startTime);
  const fetchEnd = $derived(chartWindow(fetchRange).endTime);
  const stableFetchRange = $derived(
    !isBrowser || isNaN(fetchStart) || isNaN(fetchEnd)
      ? null
      : { startTime: fetchStart, endTime: fetchEnd }
  );

  // ---- Effects: data fetching ----

  // Sync external prediction data when provided
  $effect(() => {
    if (hasExternalPredictions) {
      predictionData = options.externalPredictionData ?? null;
      predictionError = null;
    }
  });

  // Prediction fetch trigger (skipped when external predictions are provided)
  const predictionFetchTrigger = $derived.by(() => {
    if (!isBrowser || hasExternalPredictions) return null;
    const enabled = predictionEnabled.current;
    const latestEntryMills =
      serverChartData?.glucoseData?.[serverChartData.glucoseData.length - 1]?.time?.getTime() ?? 0;
    // Fetched while the service status is still unknown rather than after it: the status read and
    // this one leave together, and an answer from an unavailable service is never drawn
    // (effectiveShowPredictions gates the track and its error).
    if (
      !(options.enablePredictions ?? true) ||
      predictionServiceStatus === "unavailable" ||
      !enabled ||
      !serverChartData?.glucoseData?.length ||
      latestEntryMills === 0
    ) {
      return null;
    }
    return { enabled, latestEntryMills };
  });

  $effect(() => {
    const trigger = predictionFetchTrigger;
    if (!trigger) return;

    let cancelled = false;
    fresh(getPredictions({}))
      .then((data) => {
        if (!cancelled) {
          predictionData = data;
          predictionError = null;
        }
      })
      .catch((err) => {
        if (!cancelled) {
          console.error("Failed to fetch predictions:", err);
          predictionError = remoteErrorMessage(err, predictionsUnavailable());
          predictionData = null;
        }
      });

    return () => {
      cancelled = true;
    };
  });

  // A live window ends at now and moves with it; a named range stands still.
  const liveWindow = $derived(!options.dateRange && !realtimeOnly);
  // How many hours back the data held for the live window reaches; null while none is held.
  // svelte-ignore state_referenced_locally
  let heldHours = $state<number | null>(
    options.initialChartData ? GLUCOSE_CHART_FETCH_HOURS : null
  );
  const holdsLiveWindow = $derived(liveWindow && heldHours !== null && heldHours >= lookbackHours);

  // Held here, not made in the effect: a query nothing holds is dropped, and no refresh reaches it.
  const pageRead = $derived(
    stableFetchRange ? options.readChartData?.({ ...stableFetchRange, intervalMinutes: 5 }) : null
  );

  // Skipped once the page's data or an own read is held, which the refresh below keeps current.
  // Until a read lands, the moving range retries it every five minutes.
  $effect(() => {
    if (realtimeOnly) return;
    if (options.initialChartData || options.initialDataPending || holdsLiveWindow) return;

    const hours = liveWindow ? lookbackHours : null;
    const range = stableFetchRange;
    if (!range) return;

    let cancelled = false;
    // Once it lands, this read holds every change up to now, so only a later one asks for a refresh.
    const readState = untrack(storeState);

    const land = (data: ChartRead) => {
      if (cancelled) return;
      serverChartData = data;
      chartDataError = null;
      heldHours = hours;
      refreshedAt = Date.now();
      if (readState !== null) seenFingerprint = heldFingerprint = readState;
    };
    const fail = (err: unknown) => {
      if (cancelled) return;
      console.error("Failed to fetch chart data:", err);
      serverChartData = null;
      chartDataError = chartReadError(err);
      heldHours = null;
    };

    if (pageRead) {
      if (pageRead.error) fail(pageRead.error);
      else if (!pageRead.loading && pageRead.current) land(pageRead.current);
    } else {
      getChartData({ ...range, intervalMinutes: 5 })
        .then(land)
        .catch(fail);
    }

    return () => {
      cancelled = true;
    };
  });

  // The effect above never refetches a live window it holds, so IOB, COB, basal and treatment
  // markers are refreshed here. Triggers: realtime devicestatus creates (the AID
  // cadence), the store's backfill through the record arrays, and v4 record
  // broadcasts, legacy `treatments` socket events and app writes via
  // `treatmentRevision`, and edits and deletes of readings via `glucoseRevision`;
  // the timer covers IOB decaying with no new data.
  // Tracked while the engine's own read is out too: its answer may predate a change made then.
  const dataFingerprint = $derived(
    liveWindow && (options.initialChartData || !options.initialDataPending)
      ? [
          realtimeStore.treatmentRevision,
          realtimeStore.glucoseRevision,
          fingerprint(realtimeStore.boluses),
          fingerprint(realtimeStore.carbIntakes),
          fingerprint(realtimeStore.bgChecks),
          fingerprint(realtimeStore.notes),
          fingerprint(realtimeStore.deviceEvents),
          fingerprint(realtimeStore.basalInjections),
          fingerprint(realtimeStore.deviceStatuses),
        ].join("|")
      : null
  );

  let debounceTimer: ReturnType<typeof setTimeout> | undefined;
  let fallbackTimer: ReturnType<typeof setTimeout> | undefined;
  // A response is applied only while its sequence number is still current; a newer refresh and
  // teardown bump it.
  let refreshSeq = 0;
  // The last state acted on, and the last one a landed read holds. They differ while a refresh is
  // still to land.
  let seenFingerprint: string | null = null;
  let heldFingerprint: string | null = null;
  let skippedWhileHidden = false;
  // A frozen tab runs no timers, so it never records a skipped refresh; on return the age of
  // the window decides instead.
  let refreshedAt = Date.now();
  // svelte-ignore state_referenced_locally
  let seenInitialData = options.initialChartData;
  // The last page data there was; a reload that brings none leaves it.
  let lastPageData = seenInitialData;

  // Null until the store's own initial load, which rewrites the arrays, is done. It is done once.
  function storeState() {
    return realtimeStore.isReady ? dataFingerprint : null;
  }

  // All of what is held, its oldest minutes included, so that a late edit anywhere in it shows and
  // a sleep of any length leaves no gap in the drawn window.
  function refreshHours() {
    return Math.max(MIN_REFRESH_HOURS, untrack(() => heldHours) ?? 0);
  }

  function scheduleRefresh() {
    clearTimeout(debounceTimer);
    debounceTimer = setTimeout(refreshRecent, RECENT_REFRESH_DEBOUNCE_MS);
  }

  function refreshRecent() {
    clearTimeout(fallbackTimer);
    fallbackTimer = setTimeout(refreshRecent, RECENT_REFRESH_FALLBACK_MS);

    if (document.visibilityState === "hidden") {
      skippedWhileHidden = true;
      return;
    }
    skippedWhileHidden = false;

    const hours = refreshHours();
    const pageData = lastPageData;
    const readState = storeState();
    const seq = ++refreshSeq;
    fresh(getChartData(chartWindow(hoursEndingAt(Date.now(), hours))))
      .then((recent) => {
        if (seq !== refreshSeq) return;
        refreshedAt = Date.now();
        heldFingerprint = readState;
        const adopted = lastPageData !== pageData ? lastPageData : null;
        // Page data adopted meanwhile and read later holds the change this refresh was for.
        if (adopted && adopted.readAt > recent.readAt) return;
        // Page data can widen what is held, and this refresh was sent for the narrower window.
        if (hours < refreshHours()) scheduleRefresh();
        else serverChartData = recent;
      })
      .catch((err) => {
        if (seq === refreshSeq) console.error("Failed to refresh recent chart data:", err);
      });
  }

  // A page-data reload (every successful form submit runs invalidateAll) carries a
  // freshly computed window; take it rather than discard it.
  $effect(() => {
    const next = options.initialChartData;
    if (next === seenInitialData) return;
    seenInitialData = next;
    const current = untrack(() => serverChartData);
    if (next) {
      lastPageData = next;
      chartDataError = null;
      heldHours = GLUCOSE_CHART_FETCH_HOURS;
      if (!current || next.readAt >= current.readAt) {
        serverChartData = next;
        refreshedAt = Date.now();
        return;
      }
    }
    // The reload failed, or was read before what is held.
    if (current && liveWindow) scheduleRefresh();
  });

  $effect(() => {
    if (!isBrowser || dataFingerprint === null || !realtimeStore.isReady) return;
    // The store's own initial load rewrites these arrays; SSR data predates it by seconds.
    if (seenFingerprint === null) {
      seenFingerprint = heldFingerprint = dataFingerprint;
      return;
    }
    if (!holdsLiveWindow || dataFingerprint === seenFingerprint) return;
    seenFingerprint = dataFingerprint;
    scheduleRefresh();
  });

  $effect(() => {
    if (!isBrowser || !holdsLiveWindow) return;

    fallbackTimer = setTimeout(refreshRecent, RECENT_REFRESH_FALLBACK_MS);
    const onVisible = () => {
      if (document.visibilityState !== "visible") return;
      if (skippedWhileHidden || Date.now() - refreshedAt >= RECENT_REFRESH_FALLBACK_MS)
        scheduleRefresh();
    };
    document.addEventListener("visibilitychange", onVisible);

    return () => {
      refreshSeq++;
      // A refresh dropped here is asked for again when the window is held once more.
      seenFingerprint = heldFingerprint;
      clearTimeout(debounceTimer);
      clearTimeout(fallbackTimer);
      document.removeEventListener("visibilitychange", onVisible);
    };
  });

  // Check prediction service availability on mount
  $effect(() => {
    if (!isBrowser || !(options.enablePredictions ?? true)) return;

    let cancelled = false;
    getPredictionStatus({})
      .then((status) => {
        if (!cancelled) {
          predictionServiceStatus = status.available ? "available" : "unavailable";
        }
      })
      .catch((err) => {
        if (!cancelled) {
          console.warn("Failed to check prediction service status:", err);
          predictionServiceStatus = "unavailable";
        }
      });

    return () => {
      cancelled = true;
    };
  });

  // ---- Glucose data (merged with realtime) ----
  // Dedupe by timestamp: server data wins on collision, realtime fills gaps.
  // A keyed {#each} downstream requires a unique key per point, so the same
  // mills value must never appear twice — even if base or realtimeStore
  // emit duplicates.
  //
  // Keyed on its inputs rather than merged on each evaluation. A derived
  // Svelte has flagged dirty stays dirty for as long as more than one batch is
  // alive — the whole time a page-level `<svelte:boundary>` is awaiting — so it
  // is re-executed on every read, not once per change. This is the most-read
  // series in the app, and a fresh array from it re-dirties the chart's entire
  // extent and scale chain, which reads it again. See the note on `stableBy`.
  const mergeGlucose = stableBy(mergeRealtimeGlucose);
  const resolveThresholds = stableBy(resolveChartThresholds);

  const realtimeThresholds = $derived(
    realtimeOnly ? resolveThresholds(realtimeStore.chartThresholds) : undefined
  );

  const glucoseData = $derived(
    mergeGlucose(
      serverChartData,
      realtimeStore.entries,
      dataRange.from.getTime(),
      dataRange.to.getTime(),
      realtimeThresholds,
      realtimeOnly ? realtimeStore.glucoseGap : null
    )
  );

  return createChartDataView(
    {
      get serverChartData() {
        return serverChartData;
      },
      get glucoseData() {
        return glucoseData;
      },
      // Stryker disable next-line BlockStatement: only browser tests mount the engine
      get dataLoaded() {
        // Stryker disable next-line ConditionalExpression,LogicalOperator: only browser tests mount the engine
        return realtimeOnly && realtimeStore.currentReadingLoaded;
      },
      get thresholdsOverride() {
        return realtimeThresholds;
      },
      get predictionData() {
        return predictionData;
      },
      get predictionError() {
        return predictionError;
      },
      get chartDataError() {
        return chartDataError;
      },
      get predictionAvailability() {
        return predictionAvailability;
      },
      get effectiveShowPredictions() {
        return effectiveShowPredictions;
      },
      get nowMinute() {
        return nowMinute;
      },
      get lookbackHours() {
        return lookbackHours;
      },
      get fullDataRange() {
        return fullDataRange;
      },
      get displayDateRange() {
        return displayDateRange;
      },
      get displayDateRangeWithPredictions() {
        return displayDateRangeWithPredictions;
      },
      get fullXDomain() {
        return fullXDomain;
      },
    },
    options.onSettled
  );
}
