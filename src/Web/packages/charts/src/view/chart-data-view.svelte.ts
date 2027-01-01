import {
  type BasalDeliveryOrigin,
  type MissingTherapySetting,
  type DeviceEventType,
  type LegacyConsumableKind,
  type SystemEventType,
  StateSpanCategory,
  type ChartSpanKind,
  type TrackerCategory,
  type MealPeriod,
} from "../enums.js";
import type { ProfileActivationDto } from "../dto.js";
import type { ForecastLinePoint, PredictionData } from "../predictions.js";
import { PUMP_SYNC_STALE_MS } from "../staleness.js";
import type { TransformedChartData } from "../transform.js";
import { lineHeightAt } from "./line-height.js";
import { TREATMENT_PROXIMITY_MS } from "./proximity.js";
import { glucoseAxisMaxOrFloor, highestGlucose, type ChartThresholds } from "../thresholds.js";
import { bisector } from "d3";
// ===== Data Point Types =====

/** A single glucose reading with resolved color */
export interface GlucosePoint {
  time: Date;
  sgv: number;
  direction?: string;
  dataSource?: string;
  /**
   * Set by the server (or `markGlucoseRuns`): the reading before this one is too far back to join
   * it, so the line starts here.
   */
  startsRun?: boolean;
  /** `Below` or `Above` when glucose was past what the sensor can measure, so `sgv` is a stand-in. */
  outsideSensorRange?: string;
  /** What the sensor read, in mg/dL, when `sgv` is the smoothed value in its place. */
  unsmoothed?: number;
  color: string;
}

/**
 * A time-series point with a numeric value (IOB, COB); null where the value is unknown, drawn as a
 * gap
 */
export interface SeriesPoint {
  time: Date;
  value: number | null;
  /** On insulin on board: it holds an extended bolus as if all of it was given at its start. */
  extendedBolusCountedWhole?: boolean;
}

/** A bolus marker from the chart data */
export interface BolusMarkerData {
  time: Date;
  insulin?: number;
  bolusType?: string;
  isOverride?: boolean;
  treatmentId?: string;
  recordId?: string;
  dataSource?: string;
  /** The basal area shows when the extended part of this bolus was given. */
  extendedPartInBasal?: boolean;
  [key: string]: unknown;
}

/** A carb marker from the chart data */
export interface CarbMarkerData {
  time: Date;
  carbs?: number;
  label?: string;
  mealPeriod?: MealPeriod;
  treatmentId?: string;
  recordId?: string;
  isOffset?: boolean;
  dataSource?: string;
  [key: string]: unknown;
}

/** A device event marker from the chart data */
export interface DeviceEventMarkerData {
  time: Date;
  eventType?: DeviceEventType;
  renewal?: LegacyConsumableKind;
  color: string;
  treatmentId?: string;
  recordId?: string;
  isInferred?: boolean;
  [key: string]: unknown;
}

/** A system event marker from the chart data */
export interface SystemEventMarkerData {
  time: Date;
  id?: string;
  eventType?: SystemEventType;
  color: string;
  [key: string]: unknown;
}

/** A basal injection marker from the chart data */
export interface BasalInjectionMarkerData {
  time: Date;
  id: string;
  units: number;
  insulinName?: string | null;
}

/** A fluid intake record from the chart data */
export interface FluidMarkerData {
  time: Date;
  volumeMl: number;
}

/** A BG check (fingerprick) marker from the chart data */
export interface BgCheckMarkerData {
  time: Date;
  glucose: number;
  glucoseType?: string | null;
  treatmentId?: string | null;
  recordId?: string | null;
}

/** A note from the chart data. One that does not stand alone has no mark of its own. */
export interface ChartNoteData {
  time: Date;
  id: string;
  text: string;
  author?: string | null;
  standsAlone: boolean;
}

/** A tracker expiration marker */
export interface TrackerMarkerData {
  time: Date;
  id?: string;
  category?: TrackerCategory;
  color: string;
  [key: string]: unknown;
}

/** A state span (pump mode, override, profile, activity, temp basal, basal delivery) */
export interface StateSpan {
  id?: string;
  kind?: ChartSpanKind;
  category?: StateSpanCategory;
  state?: string;
  startTime: Date;
  endTime: Date | null;
  color: string;
  metadata?: Record<string, unknown> | null;
  profileActivation?: ProfileActivationDto | null;
}

/** A state span with display-clipped start/end times */
export interface DisplaySpan extends StateSpan {
  displayStart: Date;
  displayEnd: Date;
}

/** A temporary target with display-clipped start/end times; bounds in mg/dL */
export type DisplayTemporaryTargetSpan = TransformedChartData["temporaryTargetSpans"][number] & {
  displayStart: Date;
  displayEnd: Date;
};

/** A temp basal span with extracted rate/percent */
export interface DisplayTempBasalSpan extends DisplaySpan {
  rate: number | null;
  percent: number | null;
}

/** Basal delivery span with rate and origin */
export interface BasalDeliverySpan {
  id?: string;
  startTime: Date;
  endTime: Date | null;
  rate?: number;
  origin?: BasalDeliveryOrigin;
  fillColor: string;
  strokeColor: string;
  [key: string]: unknown;
}

/** Display-clipped basal delivery span */
export interface DisplayBasalDeliverySpan extends BasalDeliverySpan {
  displayStart: Date;
  displayEnd: Date;
}

/** Stale basal time range */
export interface StaleBasalRange {
  start: Date;
  end: Date;
}

const metadataNumber = (value: unknown): number | undefined =>
  typeof value === "number" ? value : undefined;

/** A basal series point with its colours resolved to CSS values */
export type ChartBasalPoint = TransformedChartData["basalSeries"][number];

/** Time inside the basal series with no known rate. */
export interface BasalGap {
  start: Date;
  end: Date;
}

/** Scheduled basal point for the dotted overlay; no rate where no schedule covers the point. */
export interface ScheduledBasalPoint {
  timestamp?: number;
  rate?: number;
}

/** All lookup functions for tooltip and inspection consumers */
export interface SeriesFinders {
  findSeriesValue: <T extends { time: Date }>(series: T[], time: Date) => T | undefined;
  /** The step in force at `time`: one that starts then is. None before the first. */
  findBasalValue: <T extends { timestamp?: number }>(series: T[], time: Date) => T | undefined;
  findNearbyBolus: (time: Date) => BolusMarkerData | undefined;
  findNearbyCarbs: (time: Date) => CarbMarkerData | undefined;
  findNearbyBgCheck: (time: Date) => BgCheckMarkerData | undefined;
  findNearbyFluid: (time: Date) => FluidMarkerData | undefined;
  /** Every note near `time`, oldest first, those with no mark of their own included. */
  findNearbyNotes: (time: Date) => ChartNoteData[];
  findNearbyInvalidGlucose: (time: Date) => GlucosePoint | undefined;
  findNearbyGlucose: (time: Date) => GlucosePoint | undefined;
  /** Whether `point` is one of the readings the sensor marked invalid (`invalidGlucoseData`). */
  isInvalidReading: (point: GlucosePoint) => boolean;
  findNearbyDeviceEvent: (time: Date) => DeviceEventMarkerData | undefined;
  findActivePumpMode: (time: Date) => DisplaySpan | undefined;
  findActiveOverride: (time: Date) => DisplaySpan | undefined;
  findActiveTemporaryTarget: (time: Date) => DisplayTemporaryTargetSpan | undefined;
  findActiveProfile: (time: Date) => DisplaySpan | undefined;
  findActiveActivities: (time: Date) => DisplaySpan[];
  findActiveTempBasal: (time: Date) => DisplayTempBasalSpan | undefined;
  findActiveBasalDelivery: (time: Date) => DisplayBasalDeliverySpan | undefined;
  findNearbySystemEvent: (time: Date) => SystemEventMarkerData | undefined;
  /** Check whether a given time falls inside the stale basal range */
  isStaleBasalTime: (time: Date) => boolean;
  /**
   * The last glucose reading before `time`: given a reading's own time, the one before it. None
   * across a break in the line, so no change is taken over missing readings.
   */
  findPreviousGlucose: (time: Date) => GlucosePoint | undefined;
}

/**
 * Whether the chart will have predictions to show: `unknown` until the prediction status read
 * settles, `available` once it reports the service up or when the caller supplies predictions of
 * its own, `unavailable` otherwise.
 */
export type PredictionAvailability = "unknown" | "available" | "unavailable";

/** Every series, span and finder a chart reads, derived reactively from its source. */
export interface ChartDataView {
  // Server / merged data
  readonly serverChartData: TransformedChartData | null;
  /** False until the source has answered, with data, with none or with an error. */
  readonly dataLoaded: boolean;

  // Glucose (merged with realtime)
  readonly glucoseData: GlucosePoint[];
  /**
   * The readings the sensor marked invalid, which the server sends apart from `glucoseData`: drawn
   * marked, and read by nothing else.
   */
  readonly invalidGlucoseData: GlucosePoint[];
  /**
   * Every reading the pointer can land on, oldest first: `glucoseData` and `invalidGlucoseData`
   * together, so the tooltip reaches each invalid reading of an episode.
   */
  readonly hoverGlucoseData: GlucosePoint[];

  // Predictions
  readonly predictionData: PredictionData | null;
  readonly predictionError: string | null;
  /** Why the last chart-data fetch was refused, or null when it was not. */
  readonly chartDataError: string | null;
  readonly predictionAvailability: PredictionAvailability;
  readonly effectiveShowPredictions: boolean;

  // Time ranges
  readonly nowMinute: number;
  readonly lookbackHours: number;
  readonly fullDataRange: { from: Date; to: Date };
  readonly displayDateRange: { from: Date; to: Date };
  readonly displayDateRangeWithPredictions: { from: Date; to: Date };
  readonly fullXDomain: { from: Date; to: Date };

  // Series
  readonly bolusMarkers: BolusMarkerData[];
  readonly carbMarkers: CarbMarkerData[];
  readonly deviceEventMarkers: DeviceEventMarkerData[];
  readonly basalInjectionMarkers: BasalInjectionMarkerData[];
  readonly bgCheckMarkers: BgCheckMarkerData[];
  readonly notes: ChartNoteData[];
  readonly fluidMarkers: FluidMarkerData[];
  readonly iobData: SeriesPoint[];
  readonly cobData: SeriesPoint[];
  readonly basalData: ChartBasalPoint[];
  readonly scheduledBasalData: ScheduledBasalPoint[];
  readonly hasScheduledBasal: boolean;
  /** Where the basal track has no rate to draw. */
  readonly basalGaps: BasalGap[];
  /**
   * Where the last rate of the basal series ends, in Unix milliseconds: the end of the window, or
   * now when that is earlier.
   */
  readonly basalUntil: number;
  /** The server's axis limits; undefined until it answers. */
  readonly maxIOB: number | undefined;
  readonly minIOB: number | undefined;
  readonly maxCob: number | undefined;
  readonly maxBasalRate: number | undefined;
  /** The read scopes of the categories the viewer's access left out; empty before the first read. */
  readonly withheldCategories: readonly string[];
  /** The settings whose absence left an IOB in `iobData` null; empty when the server gave none. */
  readonly iobMissingSettings: readonly MissingTherapySetting[];
  /** The settings whose absence left a COB in `cobData` null; empty when the server gave none. */
  readonly cobMissingSettings: readonly MissingTherapySetting[];

  // Thresholds
  /** Null while the person's are not known; see `resolveChartThresholds`. */
  readonly thresholds: ChartThresholds | null;
  /**
   * The top of the glucose axis in mg/dL (`glucoseAxisMaxOrFloor`) for a chart whose time axis
   * spans `window`: over every value on the glucose scale inside it, which is the readings, the
   * invalid ones, the unsmoothed ones, the finger sticks and the `forecast` lines the chart draws
   * (`drawnForecast`), and over the height of each line where it crosses an edge of the window. A
   * chart that leaves some of them out is sized for them too, so one set of data has one axis
   * wherever it is drawn and whatever the legend hides.
   */
  readonly glucoseAxisMaxOver: (
    window: { from: Date; to: Date },
    forecast?: readonly Pick<ForecastLinePoint, "time" | "sgv">[][]
  ) => number;
  readonly medianGlucose: number;

  // State spans (processed / display-clipped)
  readonly displayPumpModeSpans: DisplaySpan[];
  readonly displayOverrideSpans: DisplaySpan[];
  readonly displayTemporaryTargetSpans: DisplayTemporaryTargetSpan[];
  readonly displayProfileSpans: DisplaySpan[];
  readonly displayActivitySpans: DisplaySpan[];
  /** The time statistics leave out, which the chart shades over its readings. */
  readonly displayDataExclusionSpans: DisplaySpan[];
  readonly displayTempBasalSpans: DisplayTempBasalSpan[];
  readonly displayBasalDeliverySpans: DisplayBasalDeliverySpan[];
  readonly displaySystemEvents: SystemEventMarkerData[];

  // Tracker markers (display-filtered)
  readonly displayTrackerMarkers: TrackerMarkerData[];

  // Stale basal
  readonly staleBasalData: StaleBasalRange | null;

  // Pump mode
  /** Undefined when there is no mode data. */
  readonly currentPumpMode: string | undefined;
  /** When `currentPumpMode` was last known to be true; null while it is current. */
  readonly pumpModeLastKnownMills: number | null;
  readonly uniquePumpModes: string[];

  // Series finders
  readonly finders: SeriesFinders;
}

// ===== Date helpers =====
// Outside the factory: svelte/prefer-svelte-reactivity reports every Date built
// inside an exported function, and none of these is ever mutated.

function dateSpan(startMs: number, endMs: number): { start: Date; end: Date } {
  return { start: new Date(startMs), end: new Date(endMs) };
}

function dateRange(fromMs: number, toMs: number): { from: Date; to: Date } {
  return { from: new Date(fromMs), to: new Date(toMs) };
}

function processSpans<T extends { startTime: Date; endTime?: Date | null }>(
  spans: T[],
  rangeStart: number,
  rangeEnd: number
) {
  if (!spans) return [];
  return spans
    .filter((span) => {
      const spanStart = span.startTime.getTime();
      const spanEnd = span.endTime?.getTime() ?? rangeEnd;
      return spanEnd > rangeStart && spanStart < rangeEnd;
    })
    .map((span) => ({
      ...span,
      displayStart: new Date(Math.max(span.startTime.getTime(), rangeStart)),
      displayEnd: new Date(Math.min(span.endTime?.getTime() ?? rangeEnd, rangeEnd)),
    }));
}

/**
 * What the fetch, realtime and prediction layers hand the pure derivations. `thresholdsOverride`
 * stands in for the server payload's thresholds unless undefined; null is "not known", as is having
 * no server payload. `dataLoaded` is for a source that draws readings without a server payload:
 * whether its readings have been read.
 */
export type ChartDataViewSource = {
  readonly thresholdsOverride?: ChartThresholds | null;
  readonly dataLoaded?: boolean;
} & Pick<
  ChartDataView,
  | "serverChartData"
  | "glucoseData"
  | "predictionData"
  | "predictionError"
  | "chartDataError"
  | "predictionAvailability"
  | "effectiveShowPredictions"
  | "nowMinute"
  | "lookbackHours"
  | "fullDataRange"
  | "displayDateRange"
  | "displayDateRangeWithPredictions"
  | "fullXDomain"
>;

/**
 * Every series, span and finder a chart reads, derived from `source`. Pass `source` as getters: it
 * is read reactively, not captured. `onSettled` fires once, when the read first finishes:
 * `serverChartData` becomes non-null or `chartDataError` is set.
 */
export function createChartDataView(
  source: ChartDataViewSource,
  onSettled?: () => void
): ChartDataView {
  const serverChartData = $derived(source.serverChartData);

  // Stryker disable next-line BooleanLiteral: an effect does not run in the node suite, which renders on the server; chart-data-view.svelte.test.ts (onSettled) fails when it starts true
  let settledFired = false;
  $effect(() => {
    // Stryker disable next-line ConditionalExpression,LogicalOperator,EqualityOperator,BooleanLiteral: an effect does not run in the node suite, which renders on the server; chart-data-view.svelte.test.ts (onSettled) pins data, "fires once when the read fails", once and both together, and ReplayView.svelte.test.ts the failed flag
    if ((serverChartData || source.chartDataError !== null) && !settledFired) {
      // Stryker disable next-line BooleanLiteral: an effect does not run in the node suite, which renders on the server; chart-data-view.svelte.test.ts (onSettled) fires twice when it is not set
      settledFired = true;
      // Stryker disable next-line OptionalChaining: an effect does not run in the node suite, which renders on the server; ReportGlucoseChart.svelte.test.ts and the createStaticChartView tests in chart-data-view.svelte.test.ts build an engine with no callback
      onSettled?.();
    }
  });
  const glucoseData = $derived(source.glucoseData);
  const dataLoaded = $derived(
    serverChartData !== null ||
      source.chartDataError !== null ||
      glucoseData.length > 0 ||
      source.dataLoaded === true
  );
  const invalidGlucoseData = $derived(serverChartData?.invalidGlucoseData ?? []);
  const hoverGlucoseData = $derived(
    invalidGlucoseData.length === 0
      ? glucoseData
      : [...glucoseData, ...invalidGlucoseData].sort((a, b) => a.time.getTime() - b.time.getTime())
  );
  const fullDataRange = $derived(source.fullDataRange);
  const displayDateRange = $derived(source.displayDateRange);

  // ---- Series derivations ----
  const bolusMarkers = $derived(serverChartData?.bolusMarkers ?? []);
  const carbMarkers = $derived(serverChartData?.carbMarkers ?? []);
  const deviceEventMarkers = $derived(serverChartData?.deviceEventMarkers ?? []);
  const basalInjectionMarkers = $derived(serverChartData?.basalInjectionMarkers ?? []);
  const bgCheckMarkers = $derived(serverChartData?.bgCheckMarkers ?? []);
  const notes = $derived(serverChartData?.notes ?? []);
  const fluidMarkers = $derived(serverChartData?.fluidMarkers ?? []);
  const iobData = $derived(serverChartData?.iobSeries ?? []);
  const cobData = $derived(serverChartData?.cobSeries ?? []);
  // The server fills the schedule to the end of the window, which can be after now.
  const basalData = $derived(
    (serverChartData?.basalSeries ?? []).filter((p) => (p.timestamp ?? 0) < source.nowMinute)
  );
  const maxIOB = $derived(serverChartData?.maxIob);
  const minIOB = $derived(serverChartData?.minIob);
  const maxCob = $derived(serverChartData?.maxCob);
  const withheldCategories = $derived(serverChartData?.withheldCategories ?? []);
  const iobMissingSettings = $derived(serverChartData?.iobMissingSettings ?? []);
  const cobMissingSettings = $derived(serverChartData?.cobMissingSettings ?? []);

  // The last point of the series holds to here.
  const basalUntil = $derived(Math.min(displayDateRange.to.getTime(), source.nowMinute));

  // A run that ends where no schedule covers the next point gets a closing point at
  // that time, and the last run one where the series ends, as BasalTrack does for its
  // delivery runs: curveStepAfter draws a step only towards a following point in the
  // same defined run.
  const scheduledBasalData = $derived.by(() => {
    const points: ScheduledBasalPoint[] = [];
    for (const d of basalData) {
      const previous = points[points.length - 1];
      if (d.scheduledRate == null && previous?.rate != null) {
        points.push({ timestamp: d.timestamp, rate: previous.rate });
      }
      points.push({ timestamp: d.timestamp, rate: d.scheduledRate });
    }
    const last = points[points.length - 1];
    if (last?.rate != null && basalUntil > (last.timestamp ?? 0)) {
      points.push({ timestamp: basalUntil, rate: last.rate });
    }
    return points;
  });
  const hasScheduledBasal = $derived(scheduledBasalData.some((d) => d.rate != null));
  const basalGaps = $derived.by((): BasalGap[] => {
    return basalData.flatMap((d, i) => {
      if (d.rate != null) return [];
      const start = d.timestamp ?? 0;
      const end = basalData[i + 1]?.timestamp ?? basalUntil;
      return end > start ? [dateSpan(start, end)] : [];
    });
  });
  // A gap beside no rate above 0 still needs a track to be drawn on, so it gets one of 1 U/h.
  const maxBasalRate = $derived(
    serverChartData?.maxBasalRate === 0 && basalGaps.length > 0 ? 1 : serverChartData?.maxBasalRate
  );

  // ---- Thresholds ----
  const resolvedThresholds = $derived(
    source.thresholdsOverride !== undefined
      ? source.thresholdsOverride
      : (serverChartData?.thresholds ?? null)
  );

  function glucoseAxisMaxOver(
    window: { from: Date; to: Date },
    forecast: readonly Pick<ForecastLinePoint, "time" | "sgv">[][] = []
  ): number {
    const from = window.from.getTime();
    const to = window.to.getTime();
    const inWindow = (p: { time: Date }) => p.time.getTime() >= from && p.time.getTime() <= to;
    const lines = [glucoseData, ...forecast];
    return glucoseAxisMaxOrFloor(
      highestGlucose([
        ...[...lines.flat(), ...invalidGlucoseData].filter(inWindow).map((p) => p.sgv),
        ...glucoseData.filter(inWindow).flatMap((p) => p.unsmoothed ?? []),
        ...bgCheckMarkers.filter(inWindow).map((p) => p.glucose),
        ...lines.flatMap((line) => [lineHeightAt(line, from), lineHeightAt(line, to)]),
      ])
    );
  }

  const medianGlucose = $derived.by(() => {
    if (glucoseData.length === 0) return 100;
    const sorted = [...glucoseData].sort((a, b) => a.sgv - b.sgv);
    const mid = Math.floor(sorted.length / 2);
    return sorted.length % 2 !== 0 ? sorted[mid].sgv : (sorted[mid - 1].sgv + sorted[mid].sgv) / 2;
  });

  // ---- State spans ----
  const pumpModeSpans = $derived(serverChartData?.pumpModeSpans ?? []);
  const overrideSpans = $derived(serverChartData?.overrideSpans ?? []);
  const temporaryTargetSpans = $derived(serverChartData?.temporaryTargetSpans ?? []);
  const profileSpans = $derived(serverChartData?.profileSpans ?? []);
  const activitySpans = $derived(serverChartData?.activitySpans ?? []);
  const dataExclusionSpans = $derived(serverChartData?.dataExclusionSpans ?? []);
  const tempBasalSpans = $derived(serverChartData?.tempBasalSpans ?? []);
  const basalDeliverySpans = $derived(serverChartData?.basalDeliverySpans ?? []);
  const systemEvents = $derived(serverChartData?.systemEventMarkers ?? []);
  const trackerMarkers = $derived(serverChartData?.trackerMarkers ?? []);

  const processedStateSpans = $derived.by(() => {
    const rangeStart = fullDataRange.from.getTime();
    const rangeEnd = fullDataRange.to.getTime();

    const pumpMode = processSpans(pumpModeSpans, rangeStart, rangeEnd);

    const override = processSpans(overrideSpans, rangeStart, rangeEnd);

    const temporaryTarget = processSpans(temporaryTargetSpans, rangeStart, rangeEnd);

    const profile = processSpans(profileSpans, rangeStart, rangeEnd);

    const activity = processSpans(activitySpans, rangeStart, rangeEnd);

    const dataExclusion = processSpans(dataExclusionSpans, rangeStart, rangeEnd);

    const tempBasal = processSpans(tempBasalSpans, rangeStart, rangeEnd).map((span) => ({
      ...span,
      rate: metadataNumber(span.metadata?.rate) ?? metadataNumber(span.metadata?.absolute) ?? null,
      percent: metadataNumber(span.metadata?.percent) ?? null,
    }));

    const basalDelivery = processSpans(basalDeliverySpans, rangeStart, rangeEnd);

    const events = systemEvents.filter((event) => {
      const eventTime = event.time.getTime();
      return eventTime >= rangeStart && eventTime <= rangeEnd;
    });

    return {
      pumpMode,
      override,
      temporaryTarget,
      profile,
      activity,
      dataExclusion,
      tempBasal,
      basalDelivery,
      events,
    };
  });

  const displayPumpModeSpans = $derived(processedStateSpans.pumpMode);
  const displayOverrideSpans = $derived(processedStateSpans.override);
  const displayTemporaryTargetSpans = $derived(processedStateSpans.temporaryTarget);
  const displayProfileSpans = $derived(processedStateSpans.profile);
  const displayActivitySpans = $derived(processedStateSpans.activity);
  const displayDataExclusionSpans = $derived(processedStateSpans.dataExclusion);
  const displayTempBasalSpans = $derived(processedStateSpans.tempBasal);
  const displayBasalDeliverySpans = $derived(processedStateSpans.basalDelivery);
  const displaySystemEvents = $derived(processedStateSpans.events);

  // ---- Tracker markers filtered to display range ----
  const displayTrackerMarkers = $derived.by(() => {
    const rangeStart = displayDateRange.from.getTime();
    const predEnd = source.predictionData
      ? source.displayDateRangeWithPredictions.to.getTime()
      : displayDateRange.to.getTime();
    return trackerMarkers
      .filter((m) => {
        const t = m.time.getTime();
        return t >= rangeStart && t <= predEnd;
      })
      .sort((a, b) => a.time.getTime() - b.time.getTime());
  });

  // ---- Stale basal detection ----
  const lastPumpSyncTime = $derived(serverChartData?.lastPumpSyncMills ?? 0);

  const staleBasalData = $derived.by(() => {
    if (lastPumpSyncTime === 0) return null;
    const rangeEndTime = displayDateRange.to.getTime();
    const timeSinceLastUpdate = rangeEndTime - lastPumpSyncTime;
    const rangeStartTime = displayDateRange.from.getTime();
    if (timeSinceLastUpdate > PUMP_SYNC_STALE_MS && lastPumpSyncTime >= rangeStartTime) {
      return dateSpan(lastPumpSyncTime, rangeEndTime);
    }
    return null;
  });

  // ---- Pump mode ----
  const currentPumpModeSpan = $derived.by(() => {
    const now = Date.now();
    // A suspension and the mode under it can both be open: the newest start is the one in force.
    const byStart = [...displayPumpModeSpans].sort(
      (a, b) => b.startTime.getTime() - a.startTime.getTime()
    );
    const activeSpan = byStart.find((span) => {
      const spanEnd = span.endTime?.getTime() ?? now + 1;
      return span.startTime.getTime() <= now && spanEnd >= now;
    });
    if (activeSpan) return activeSpan;
    // A loop suspension that ended says nothing of the mode the loop went back to.
    return byStart
      .filter((span) => span.category !== StateSpanCategory.LoopSuspension)
      .sort((a, b) => (b.endTime?.getTime() ?? now) - (a.endTime?.getTime() ?? now))[0];
  });
  const currentPumpMode = $derived(currentPumpModeSpan?.state || undefined);

  // A mode that has ended is old from its end, however recent the sync. One that started after the
  // last sync is itself a report of the pump. A window that ended before now shows what was true
  // then, so its mode has no age.
  const pumpModeLastKnownMills = $derived.by(() => {
    const now = source.nowMinute;
    if (!currentPumpModeSpan || now - displayDateRange.to.getTime() > PUMP_SYNC_STALE_MS)
      return null;
    const end = currentPumpModeSpan.endTime?.getTime();
    if (end !== undefined && end < now) return end;
    const lastKnown = Math.max(lastPumpSyncTime, currentPumpModeSpan.startTime.getTime());
    return now - lastKnown > PUMP_SYNC_STALE_MS ? lastKnown : null;
  });

  const uniquePumpModes = $derived(
    displayPumpModeSpans
      .map((s) => s.state ?? "")
      .filter((state, i, states) => states.indexOf(state) === i)
  );

  // ---- Series finders ----
  const bisectDate = bisector((d: { time: Date }) => d.time).left;
  const bisectTimestamp = bisector((d: { timestamp?: number }) => d.timestamp ?? 0).right;

  function findSeriesValue<T extends { time: Date }>(series: T[], time: Date): T | undefined {
    const i = bisectDate(series, time, 1);
    const d0 = series[i - 1];
    const d1 = series[i];
    if (!d0) return d1;
    if (!d1) return d0;
    return time.getTime() - d0.time.getTime() > d1.time.getTime() - time.getTime() ? d1 : d0;
  }

  function findBasalValue<T extends { timestamp?: number }>(
    series: T[],
    time: Date
  ): T | undefined {
    return series[bisectTimestamp(series, time.getTime()) - 1];
  }

  /**
   * The marker closest to `time` within the proximity window; the earlier one on a tie, whatever
   * the array order.
   */
  function nearestTo<T extends { time: Date }>(markers: T[], time: Date) {
    let nearest: T | undefined;
    let nearestGap = TREATMENT_PROXIMITY_MS;
    for (const marker of markers) {
      const gap = Math.abs(marker.time.getTime() - time.getTime());
      if (
        gap < nearestGap ||
        (gap === nearestGap && nearest && marker.time.getTime() < nearest.time.getTime())
      ) {
        nearest = marker;
        nearestGap = gap;
      }
    }
    return nearest;
  }

  const findNearbyBolus = (time: Date) => nearestTo(bolusMarkers, time);
  const findNearbyCarbs = (time: Date) => nearestTo(carbMarkers, time);
  const findNearbyBgCheck = (time: Date) => nearestTo(bgCheckMarkers, time);
  const findNearbyFluid = (time: Date) => nearestTo(fluidMarkers, time);
  const findNearbyNotes = (time: Date) =>
    notes
      .filter((note) => Math.abs(note.time.getTime() - time.getTime()) < TREATMENT_PROXIMITY_MS)
      .sort((a, b) => a.time.getTime() - b.time.getTime());
  const findNearbyInvalidGlucose = (time: Date) => nearestTo(invalidGlucoseData, time);
  const findNearbyGlucose = (time: Date) => nearestTo(hoverGlucoseData, time);
  const isInvalidReading = (point: GlucosePoint) =>
    invalidGlucoseData.some((reading) => reading === point);
  const findNearbyDeviceEvent = (time: Date) => nearestTo(deviceEventMarkers, time);

  function findActiveSpan<T extends { startTime: Date; endTime?: Date | null }>(
    spans: T[],
    time: Date,
    findAll: false
  ): T | undefined;
  function findActiveSpan<T extends { startTime: Date; endTime?: Date | null }>(
    spans: T[],
    time: Date,
    findAll: true
  ): T[];
  function findActiveSpan<T extends { startTime: Date; endTime?: Date | null }>(
    spans: T[],
    time: Date,
    findAll: boolean
  ): T | T[] | undefined {
    const timeMs = time.getTime();
    const predicate = (span: T) => {
      const end = span.endTime?.getTime();
      // The span that starts where this one ends is the one in force there.
      const before = end === undefined ? timeMs <= Date.now() : timeMs < end;
      return timeMs >= span.startTime.getTime() && before;
    };
    return findAll ? spans.filter(predicate) : spans.find(predicate);
  }

  const findActivePumpMode = (time: Date) => findActiveSpan(displayPumpModeSpans, time, false);
  const findActiveOverride = (time: Date) => findActiveSpan(displayOverrideSpans, time, false);
  const findActiveTemporaryTarget = (time: Date) =>
    findActiveSpan(displayTemporaryTargetSpans, time, false);
  const findActiveProfile = (time: Date) => findActiveSpan(displayProfileSpans, time, false);
  const findActiveActivities = (time: Date) => findActiveSpan(displayActivitySpans, time, true);
  const findActiveTempBasal = (time: Date) => findActiveSpan(displayTempBasalSpans, time, false);
  const findActiveBasalDelivery = (time: Date) =>
    findActiveSpan(displayBasalDeliverySpans, time, false);

  const findNearbySystemEvent = (time: Date) => nearestTo(displaySystemEvents, time);

  function isStaleBasalTime(time: Date): boolean {
    if (!staleBasalData) return false;
    return (
      time.getTime() >= staleBasalData.start.getTime() &&
      time.getTime() <= staleBasalData.end.getTime()
    );
  }

  function findPreviousGlucose(time: Date): GlucosePoint | undefined {
    const next = bisectDate(glucoseData, time);
    return glucoseData[next]?.startsRun ? undefined : glucoseData[next - 1];
  }

  // ---- Return reactive object ----
  const finders: SeriesFinders = {
    findSeriesValue,
    findBasalValue,
    findNearbyBolus,
    findNearbyCarbs,
    findNearbyBgCheck,
    findNearbyFluid,
    findNearbyNotes,
    findNearbyInvalidGlucose,
    findNearbyGlucose,
    isInvalidReading,
    findNearbyDeviceEvent,
    findActivePumpMode,
    findActiveOverride,
    findActiveTemporaryTarget,
    findActiveProfile,
    findActiveActivities,
    findActiveTempBasal,
    findActiveBasalDelivery,
    findNearbySystemEvent,
    isStaleBasalTime,
    findPreviousGlucose,
  };

  return {
    get serverChartData() {
      return serverChartData;
    },
    get glucoseData() {
      return glucoseData;
    },
    get invalidGlucoseData() {
      return invalidGlucoseData;
    },
    get hoverGlucoseData() {
      return hoverGlucoseData;
    },
    get predictionData() {
      return source.predictionData;
    },
    get predictionError() {
      return source.predictionError;
    },
    get dataLoaded() {
      return dataLoaded;
    },
    get chartDataError() {
      return source.chartDataError;
    },
    get predictionAvailability() {
      return source.predictionAvailability;
    },
    get effectiveShowPredictions() {
      return source.effectiveShowPredictions;
    },
    get nowMinute() {
      return source.nowMinute;
    },
    get lookbackHours() {
      return source.lookbackHours;
    },
    get fullDataRange() {
      return fullDataRange;
    },
    get displayDateRange() {
      return displayDateRange;
    },
    get displayDateRangeWithPredictions() {
      return source.displayDateRangeWithPredictions;
    },
    get fullXDomain() {
      return source.fullXDomain;
    },
    get bolusMarkers() {
      return bolusMarkers;
    },
    get carbMarkers() {
      return carbMarkers;
    },
    get deviceEventMarkers() {
      return deviceEventMarkers;
    },
    get basalInjectionMarkers() {
      return basalInjectionMarkers;
    },
    get notes() {
      return notes;
    },
    get bgCheckMarkers() {
      return bgCheckMarkers;
    },
    get fluidMarkers() {
      return fluidMarkers;
    },
    get iobData() {
      return iobData;
    },
    get cobData() {
      return cobData;
    },
    get basalData() {
      return basalData;
    },
    get scheduledBasalData() {
      return scheduledBasalData;
    },
    get hasScheduledBasal() {
      return hasScheduledBasal;
    },
    get basalGaps() {
      return basalGaps;
    },
    get basalUntil() {
      return basalUntil;
    },
    get maxIOB() {
      return maxIOB;
    },
    get minIOB() {
      return minIOB;
    },
    get maxCob() {
      return maxCob;
    },
    get maxBasalRate() {
      return maxBasalRate;
    },
    get withheldCategories() {
      return withheldCategories;
    },
    get iobMissingSettings() {
      return iobMissingSettings;
    },
    get cobMissingSettings() {
      return cobMissingSettings;
    },
    get thresholds() {
      return resolvedThresholds;
    },
    glucoseAxisMaxOver,
    get medianGlucose() {
      return medianGlucose;
    },
    get displayPumpModeSpans() {
      return displayPumpModeSpans;
    },
    get displayOverrideSpans() {
      return displayOverrideSpans;
    },
    get displayTemporaryTargetSpans() {
      return displayTemporaryTargetSpans;
    },
    get displayProfileSpans() {
      return displayProfileSpans;
    },
    get displayActivitySpans() {
      return displayActivitySpans;
    },
    get displayDataExclusionSpans() {
      return displayDataExclusionSpans;
    },
    get displayTempBasalSpans() {
      return displayTempBasalSpans;
    },
    get displayBasalDeliverySpans() {
      return displayBasalDeliverySpans;
    },
    get displaySystemEvents() {
      return displaySystemEvents;
    },
    get displayTrackerMarkers() {
      return displayTrackerMarkers;
    },
    get staleBasalData() {
      return staleBasalData;
    },
    get currentPumpMode() {
      return currentPumpMode;
    },
    get pumpModeLastKnownMills() {
      return pumpModeLastKnownMills;
    },
    get uniquePumpModes() {
      return uniquePumpModes;
    },
    finders,
  };
}

/**
 * A chart over data the caller already holds, for a window it names: no fetch and no realtime
 * merge. `now` defaults to the window's end. Predictions, when given, extend the window to their
 * last point.
 */
export function createStaticChartView(options: {
  readonly data: TransformedChartData;
  readonly range: { from: Date; to: Date };
  readonly now?: number;
  readonly predictions?: PredictionData | null;
  readonly onSettled?: () => void;
}): ChartDataView {
  const predictionData = $derived(options.predictions ?? null);
  const rangeWithPredictions = $derived.by(() => {
    const last = predictionData?.curves.main.at(-1)?.timestamp;
    return last != null && last > options.range.to.getTime()
      ? dateRange(options.range.from.getTime(), last)
      : options.range;
  });
  return createChartDataView(
    {
      get serverChartData() {
        return options.data;
      },
      get glucoseData() {
        return options.data.glucoseData;
      },
      get predictionData() {
        return predictionData;
      },
      predictionError: null,
      chartDataError: null,
      get predictionAvailability() {
        return predictionData != null ? "available" : "unavailable";
      },
      get effectiveShowPredictions() {
        return predictionData != null;
      },
      get nowMinute() {
        return options.now ?? options.range.to.getTime();
      },
      get lookbackHours() {
        return (options.range.to.getTime() - options.range.from.getTime()) / 3_600_000;
      },
      get fullDataRange() {
        return options.range;
      },
      get displayDateRange() {
        return options.range;
      },
      get displayDateRangeWithPredictions() {
        return rangeWithPredictions;
      },
      get fullXDomain() {
        return rangeWithPredictions;
      },
    },
    options.onSettled
  );
}
