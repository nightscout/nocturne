<script lang="ts">
  // Mounts the real chart card with a glucose window on hand, so whether the plot is drawn
  // turns on `deferDrawing` alone.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import { createLegendState } from "@nocturne/charts";
  import { transformChartData, type DeviceEventMarkerDto } from "@nocturne/charts/core";
  import type { BasalDeliveryOrigin, MealPeriod } from "#lib/api/index.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import type { PredictionData } from "#lib/api/predictions.remote.js";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import GlucoseChartCard from "./GlucoseChartCard.svelte";

  interface Props {
    initiallyDeferred: boolean;
    showPredictions?: boolean;
    /** A forecast the caller draws in place of the server's, as Day in review does. */
    externalPredictionData?: PredictionData | null;
    /** Narrower than a phone, so the header's controls take their own line. */
    narrow?: boolean;
    glucoseUnits?: GlucoseUnits;
    carbMarkers?: {
      time: number;
      carbs: number;
      mealPeriod?: MealPeriod;
      treatmentId?: string;
      recordId?: string;
      isOffset?: boolean;
    }[];
    deviceEventMarkers?: DeviceEventMarkerDto[];
    bgCheckMarkers?: { time: number; glucose: number; recordId?: string }[];
    bolusMarkers?: {
      time: number;
      insulin: number;
      treatmentId?: string;
      recordId?: string;
      extendedPartInBasal?: boolean;
    }[];
    basalInjectionMarkers?: { id: string; time: number; units: number }[];
    basalSeries?: {
      timestamp: number;
      rate: number;
      scheduledRate: number;
      origin?: BasalDeliveryOrigin;
      drawn?: {
        rate: number;
        origin: BasalDeliveryOrigin;
        countedByBolus: { treatmentId: string; time: number; insulin: number };
      };
    }[];
    iobSeries?: { timestamp: number; value: number }[];
    cobSeries?: { timestamp: number; value: number }[];
    lastPumpSyncMills?: number;
    /** The legend shows the basal. */
    basalShown?: boolean;
    /** The person's own cuts, as the server sends them. */
    thresholds?: { veryLow: number; low: number; high: number; veryHigh: number };
    /** The readings in the window; none leaves a plot with nothing for the pointer to find. */
    glucoseData?: {
      time: number;
      sgv: number;
      direction?: string;
      outsideSensorRange?: string;
      unsmoothedBehindMgdl?: number;
    }[];
    withheldCategories?: string[];
    /** The readings the sensor marked invalid. */
    invalidGlucoseData?: { time: number; sgv: number }[];
    plotSnapshot?: string;
    recordsPlotSize?: boolean;
    /** Hands the test the setter for `deferDrawing`. */
    onready: (setDeferred: (deferred: boolean) => void) => void;
    onstore?: (store: RealtimeStore) => void;
  }

  let {
    initiallyDeferred,
    showPredictions = false,
    externalPredictionData,
    narrow = false,
    glucoseUnits,
    carbMarkers = [],
    deviceEventMarkers = [],
    bgCheckMarkers = [],
    bolusMarkers = [],
    basalInjectionMarkers = [],
    basalSeries = [],
    iobSeries = [],
    cobSeries = [],
    lastPumpSyncMills,
    basalShown = true,
    thresholds,
    glucoseData = [
      { time: Date.now() - 10 * 60 * 1000, sgv: 110 },
      { time: Date.now() - 5 * 60 * 1000, sgv: 120 },
    ],
    withheldCategories,
    invalidGlucoseData = [],
    plotSnapshot,
    recordsPlotSize,
    onready,
    onstore,
  }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore?.(store);

  const legend = createLegendState();
  // svelte-ignore state_referenced_locally
  if (!basalShown) legend.toggle("basal");

  // svelte-ignore state_referenced_locally
  const initialChartData = {
    readAt: 0,
    ...transformChartData({
      maxBasalRate: Math.max(0, ...basalSeries.map((point) => point.rate)),
      maxIob: Math.max(0, ...iobSeries.map((point) => point.value)),
      minIob: 0,
      maxCob: Math.max(0, ...cobSeries.map((point) => point.value)),
      glucoseData,
      invalidGlucoseData,
      bolusMarkers,
      carbMarkers,
      deviceEventMarkers,
      bgCheckMarkers,
      basalInjectionMarkers,
      basalSeries,
      iobSeries,
      cobSeries,
      lastPumpSyncMills,
      thresholds,
      withheldCategories,
    }),
  };

  // svelte-ignore state_referenced_locally
  let deferred = $state(initiallyDeferred);
  // svelte-ignore state_referenced_locally
  onready((value) => (deferred = value));
</script>

<div class="h-[600px] {narrow ? 'w-[340px]' : 'w-[800px]'}">
  <GlucoseChartCard
    {initialChartData}
    {showPredictions}
    {externalPredictionData}
    {glucoseUnits}
    legend={basalShown ? undefined : legend}
    {plotSnapshot}
    {recordsPlotSize}
    deferDrawing={deferred}
  />
</div>
