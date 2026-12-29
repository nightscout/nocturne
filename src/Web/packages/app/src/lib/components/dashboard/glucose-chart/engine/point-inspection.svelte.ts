import {
  BasalDeliveryOrigin,
  type BolusMarkerData,
  type CarbMarkerData,
  type ChartBasalPoint,
  type SeriesFinders,
  type InspectedGlucose,
  type SeriesPoint,
  type MealPeriod,
  type MissingTherapySetting,
} from "@nocturne/charts";
import type { EntryGroup } from "#lib/components/entries/entry-group.svelte.js";
import { noBasalScheduleLabel } from "../chart-labels.svelte.js";
import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { bgLabel, formatCarbDisplay, formatInsulinDisplay, bgText } from "#lib/utils/formatting.js";
import { measuredMgdl, rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
import { chartSpanStateLabel } from "../chart-labels.svelte";

// ===== Types =====

export type InspectionDialog = "picker" | "glucose" | "delivery" | "treatment" | null;

export interface InspectionContext {
  iob?: number;
  /** The server's reason `iob` is unknown. */
  iobMissingSettings?: readonly MissingTherapySetting[];
  cob?: number;
  /** The settings whose absence left `cob` unknown, as the server gave them. */
  cobMissingSettings?: readonly MissingTherapySetting[];
  basalRate?: number;
  scheduledBasalRate?: number;
  basalOrigin?: BasalDeliveryOrigin;
  /** The bolus that is the same insulin as the extended bolus in the basal. */
  basalCountedByBolus?: ChartBasalPoint["countedByBolus"];
  pumpMode?: string;
  overrideState?: string;
  profileName?: string;
  activityStates?: string[];
  isStaleBasal: boolean;
  nearbyBolus?: {
    time: Date;
    insulin?: number;
    bolusType?: string;
    recordId?: string;
    dataSource?: string;
    extendedPartInBasal?: boolean;
  };
  nearbyCarbs?: {
    time: Date;
    carbs?: number;
    label?: string;
    mealPeriod?: MealPeriod;
    recordId?: string;
    dataSource?: string;
  };
  nearbyBgCheck?: {
    glucose: number;
  };
  previousGlucoseValue?: number;
  /** Whole minutes from the reading before to this one. */
  minutesSincePrevious?: number;
  dataSource?: string;
}

export interface InspectionPickerOption {
  type: "glucose" | "delivery" | "treatment";
  label: string;
  preview: string;
}

export interface PointInspection {
  readonly timestamp: Date | null;
  /** The reading inspected; null while an inspected time has none near it. */
  readonly glucosePoint: InspectedGlucose | null;
  readonly context: InspectionContext | null;
  /** The entry whose details are open, when the person chose one rather than a time. */
  readonly entry: EntryGroup | null;
  readonly activeDialog: InspectionDialog;
  readonly pickerOptions: InspectionPickerOption[];
  /**
   * The fingerstick reading near the point, in the person's unit; it has no view of its own to
   * open.
   */
  readonly bgCheckSummary: string | null;
  inspect(time: Date, glucosePoint: InspectedGlucose, dataSource?: string): void;
  inspectFromTrack(time: Date): void;
  /** Opens the details of one entry, recorded at `time`. */
  inspectEntry(group: EntryGroup, time: Date): void;
  selectDialog(type: "glucose" | "delivery" | "treatment"): void;
  navigateTo(type: "glucose" | "delivery" | "treatment"): void;
  close(): void;
}

/** Series data getters needed for context gathering */
export interface InspectionSeriesData {
  iobData: () => SeriesPoint[];
  iobMissingSettings: () => readonly MissingTherapySetting[];
  cobData: () => SeriesPoint[];
  cobMissingSettings: () => readonly MissingTherapySetting[];
  basalData: () => ChartBasalPoint[];
  bolusMarkers: () => readonly BolusMarkerData[];
  carbMarkers: () => readonly CarbMarkerData[];
}

const bolusContext = (marker: BolusMarkerData | undefined): InspectionContext["nearbyBolus"] =>
  marker && {
    time: marker.time,
    insulin: marker.insulin,
    bolusType: marker.bolusType,
    recordId: marker.recordId,
    dataSource: marker.dataSource,
    extendedPartInBasal: marker.extendedPartInBasal,
  };

const carbsContext = (marker: CarbMarkerData | undefined): InspectionContext["nearbyCarbs"] =>
  marker && {
    time: marker.time,
    carbs: marker.carbs,
    label: marker.label,
    mealPeriod: marker.mealPeriod,
    recordId: marker.recordId,
    dataSource: marker.dataSource,
  };

// ===== Factory =====

export function createPointInspection(
  finders: SeriesFinders,
  seriesData: InspectionSeriesData,
  glucoseUnits: () => GlucoseUnits | undefined = () => undefined,
  /**
   * Opens the picker even at a point with only glucose to inspect, because the picker offers more
   * than inspection at `time`: logging an entry, or the entries near it.
   */
  offersMore: (time: Date) => boolean = () => false,
  /** `basalMayBeHidden` of the viewer. */
  basalHidden: () => boolean = () => false
): PointInspection {
  let timestamp = $state<Date | null>(null);
  let glucosePoint = $state<InspectedGlucose | null>(null);
  let context = $state<InspectionContext | null>(null);
  let entry = $state<EntryGroup | null>(null);
  let activeDialog = $state<InspectionDialog>(null);

  function readingPreview(point: InspectedGlucose): string {
    const side = rangeSideOf(point.outsideSensorRange);
    const value = shownGlucose(point.sgv, side, glucoseUnits());
    const reading = side ? value : `${value} ${bgLabel(glucoseUnits())}`;
    return point.invalid ? `Sensor error, ${reading}` : reading;
  }

  const pickerOptions = $derived.by((): InspectionPickerOption[] => {
    if (!context) return [];

    const opts: InspectionPickerOption[] = [];

    opts.push({
      type: "glucose",
      label: "Glucose",
      preview: glucosePoint ? readingPreview(glucosePoint) : "No glucose reading at this time",
    });

    if (context.basalRate != null) {
      const rate = context.basalRate ?? 0;
      const mode = context.pumpMode ? chartSpanStateLabel(context.pumpMode) : "Basal";
      opts.push({
        type: "delivery",
        label: "Delivery",
        preview: `${mode}, ${rate.toFixed(2)} U/hr`,
      });
    } else if (context.basalOrigin === BasalDeliveryOrigin.Unknown) {
      opts.push({
        type: "delivery",
        label: "Delivery",
        preview: noBasalScheduleLabel(basalHidden()),
      });
    }

    if (context.nearbyBolus || context.nearbyCarbs) {
      const parts: string[] = [];
      if (context.nearbyBolus?.insulin) {
        parts.push(`${formatInsulinDisplay(context.nearbyBolus.insulin)}U`);
      }
      if (context.nearbyCarbs?.carbs) {
        parts.push(`${formatCarbDisplay(context.nearbyCarbs.carbs)}g`);
      }
      opts.push({
        type: "treatment",
        label: "Treatment",
        preview: parts.join(" + ") || "Treatment",
      });
    }

    return opts;
  });

  const bgCheckSummary = $derived(
    context?.nearbyBgCheck
      ? `${bgText(context.nearbyBgCheck.glucose, glucoseUnits())} ${bgLabel(glucoseUnits())}`
      : null
  );

  function gatherContext(
    time: Date,
    point: InspectedGlucose | null,
    dataSource?: string,
    readingTime: Date = time
  ): void {
    timestamp = time;
    entry = null;
    glucosePoint = point && measuredMgdl(point.sgv) !== null ? point : null;

    const basal = finders.findBasalValue(seriesData.basalData(), time);
    const iobVal = finders.findSeriesValue(seriesData.iobData(), time);
    const cobVal = finders.findSeriesValue(seriesData.cobData(), time);
    const pumpMode = finders.findActivePumpMode(time);
    const override = finders.findActiveOverride(time);
    const profile = finders.findActiveProfile(time);
    const activities = finders.findActiveActivities(time);
    const basalDelivery = finders.findActiveBasalDelivery(time);
    const nearbyBol = finders.findNearbyBolus(time);
    const nearbyCarb = finders.findNearbyCarbs(time);
    const nearbyCheck = finders.findNearbyBgCheck(time);
    const prevPoint = finders.findPreviousGlucose(readingTime);
    const isStale = finders.isStaleBasalTime(time);

    context = {
      iob: iobVal?.value ?? undefined,
      iobMissingSettings: iobVal?.value == null ? seriesData.iobMissingSettings() : undefined,
      cob: cobVal?.value ?? undefined,
      cobMissingSettings: cobVal?.value == null ? seriesData.cobMissingSettings() : undefined,
      basalRate: basal ? basal.rate : basalDelivery?.rate,
      scheduledBasalRate: basal?.scheduledRate,
      basalOrigin: basal?.origin ?? basalDelivery?.origin,
      basalCountedByBolus: basal?.countedByBolus,
      pumpMode: pumpMode?.state,
      overrideState: override?.state,
      profileName: profile?.state,
      activityStates: activities?.map((a) => a.state ?? "").filter(Boolean),
      isStaleBasal: isStale,
      nearbyBolus: bolusContext(nearbyBol),
      nearbyCarbs: carbsContext(nearbyCarb),
      nearbyBgCheck: nearbyCheck ? { glucose: nearbyCheck.glucose } : undefined,
      // A delta from an invalid reading measures the sensor's error, and one from or to a reading past the
      // sensor's range measures its stand-in: neither is a change in glucose.
      previousGlucoseValue:
        !glucosePoint ||
        glucosePoint.invalid ||
        glucosePoint.outsideSensorRange ||
        prevPoint?.outsideSensorRange
          ? undefined
          : (measuredMgdl(prevPoint?.sgv) ?? undefined),
      minutesSincePrevious: prevPoint
        ? Math.max(1, Math.round((readingTime.getTime() - prevPoint.time.getTime()) / 60_000))
        : undefined,
      dataSource,
    };

    // Determine available contexts and decide which dialog to open
    const hasDelivery = basal != null || basalDelivery != null;
    const hasTreatment = nearbyBol != null || nearbyCarb != null;

    if (!hasDelivery && !hasTreatment && nearbyCheck == null && !offersMore(time)) {
      activeDialog = "glucose";
    } else {
      activeDialog = "picker";
    }
  }

  function inspect(time: Date, point: InspectedGlucose, dataSource?: string): void {
    gatherContext(time, point, dataSource);
  }

  function inspectFromTrack(time: Date): void {
    const nearest = finders.findNearbyGlucose(time);
    const point = nearest
      ? {
          sgv: nearest.sgv,
          color: nearest.color,
          direction: nearest.direction,
          invalid: finders.isInvalidReading(nearest),
          outsideSensorRange: nearest.outsideSensorRange,
        }
      : null;
    gatherContext(time, point, nearest?.dataSource, nearest?.time);
  }

  function inspectEntry(group: EntryGroup, time: Date): void {
    const { id } = group.entry.data;
    inspectFromTrack(time);
    entry = group;
    // The nearest dose can be another one than the entry.
    const isEntry = (marker: { recordId?: string }) => id != null && marker.recordId === id;
    context = {
      ...context!,
      nearbyBolus: bolusContext(seriesData.bolusMarkers().find(isEntry)),
      nearbyCarbs: carbsContext(seriesData.carbMarkers().find(isEntry)),
    };
    activeDialog = "treatment";
  }

  function selectDialog(type: "glucose" | "delivery" | "treatment"): void {
    activeDialog = type;
  }

  function navigateTo(type: "glucose" | "delivery" | "treatment"): void {
    activeDialog = type;
  }

  function close(): void {
    activeDialog = null;
    timestamp = null;
    glucosePoint = null;
    context = null;
    entry = null;
  }

  return {
    get timestamp() {
      return timestamp;
    },
    get glucosePoint() {
      return glucosePoint;
    },
    get context() {
      return context;
    },
    get entry() {
      return entry;
    },
    get activeDialog() {
      return activeDialog;
    },
    get pickerOptions() {
      return pickerOptions;
    },
    get bgCheckSummary() {
      return bgCheckSummary;
    },
    inspect,
    inspectFromTrack,
    inspectEntry,
    selectDialog,
    navigateTo,
    close,
  };
}

/**
 * Opens the dialog `activeDialog` names and closes the others. A dialog that drops its own `open`
 * while still active (dismissed, or its import failed) closes the inspection, so the next inspect
 * is a real change and opens it again.
 *
 * Call during component initialization: the watcher is an `$effect`.
 */
export function syncInspectionDialogs(
  inspection: () => PointInspection | undefined,
  dialogs: Record<"glucose" | "delivery" | "treatment", { open: boolean }>
): void {
  let last: InspectionDialog = null;

  $effect(() => {
    const current = inspection();
    const active = current?.activeDialog ?? null;
    // Read on every run, so a dialog dropping its `open` re-runs this.
    const shown = {
      picker: true,
      glucose: dialogs.glucose.open,
      delivery: dialogs.delivery.open,
      treatment: dialogs.treatment.open,
    };
    if (active !== last) {
      last = active;
      dialogs.glucose.open = active === "glucose";
      dialogs.delivery.open = active === "delivery";
      dialogs.treatment.open = active === "treatment";
    } else if (active && !shown[active]) {
      current?.close();
    }
  });
}
