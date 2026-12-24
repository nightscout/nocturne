<script lang="ts">
  // Mounts the real chart card with a glucose window on hand, so whether the plot is drawn
  // turns on `deferDrawing` alone.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import { transformChartData } from "@nocturne/charts/core";
  import type { MealPeriod } from "#lib/api/index.js";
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
    carbMarkers?: { time: number; carbs: number; mealPeriod?: MealPeriod }[];
    bgCheckMarkers?: { time: number; glucose: number }[];
    bolusMarkers?: { time: number; insulin: number }[];
    basalSeries?: { timestamp: number; rate: number; scheduledRate: number }[];
    /** The person's own cuts, as the server sends them. */
    thresholds?: { veryLow: number; low: number; high: number; veryHigh: number };
    /** The readings in the window; none leaves a plot with nothing for the pointer to find. */
    glucoseData?: {
      time: number;
      sgv: number;
      direction?: string;
      outsideSensorRange?: string;
    }[];
    withheldCategories?: string[];
    stateSpansWithheld?: boolean;
    plotSnapshot?: string;
    /** Hands the test the setter for `deferDrawing`. */
    onready: (setDeferred: (deferred: boolean) => void) => void;
  }

  let {
    initiallyDeferred,
    showPredictions = false,
    externalPredictionData,
    narrow = false,
    glucoseUnits,
    carbMarkers = [],
    bgCheckMarkers = [],
    bolusMarkers = [],
    basalSeries = [],
    thresholds,
    glucoseData = [
      { time: Date.now() - 10 * 60 * 1000, sgv: 110 },
      { time: Date.now() - 5 * 60 * 1000, sgv: 120 },
    ],
    withheldCategories,
    stateSpansWithheld,
    plotSnapshot,
    onready,
  }: Props = $props();

  createTestRealtimeStore();

  // svelte-ignore state_referenced_locally
  const initialChartData = {
    readAt: 0,
    ...transformChartData({
      maxBasalRate: Math.max(0, ...basalSeries.map((point) => point.rate)),
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData,
      bolusMarkers,
      carbMarkers,
      bgCheckMarkers,
      basalSeries,
      thresholds,
      withheldCategories,
      stateSpansWithheld,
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
    {plotSnapshot}
    deferDrawing={deferred}
  />
</div>
