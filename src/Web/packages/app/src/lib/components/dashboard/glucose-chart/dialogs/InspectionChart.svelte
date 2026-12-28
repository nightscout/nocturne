<script lang="ts">
  import type { GlucoseThresholds } from "@nocturne/charts/core";
  import type { PredictionData } from "#lib/api/predictions.remote.js";
  import GlucoseResponseChart from "./GlucoseResponseChart.svelte";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";

  interface Props {
    glucoseUnits?: GlucoseUnits;
    glucoseData: {
      time: Date;
      sgv: number;
      color: string;
      startsRun?: boolean;
      outsideSensorRange?: string;
    }[];
    centerTime: Date;
    predictionData: PredictionData | null;
    /** Null while the person's are not known. */
    thresholds: GlucoseThresholds | null;
    beforeMs: number;
    afterMs: number;
    label?: string;
  }

  let {
    glucoseData,
    centerTime,
    predictionData,
    thresholds,
    beforeMs,
    afterMs,
    label,
    glucoseUnits,
  }: Props = $props();

  // Predictions can reach past afterMs, so the window stretches to cover them.
  const windowedGlucoseData = $derived.by(() => {
    const centerMs = centerTime.getTime();
    const minMs = centerMs - beforeMs;
    const horizonMs = centerMs + afterMs;
    const predictionHorizonMs = predictionData?.curves.main.length
      ? Math.max(...predictionData.curves.main.map((p) => p.timestamp))
      : horizonMs;
    const maxMs = Math.max(horizonMs, predictionHorizonMs);
    return glucoseData.filter((d) => {
      const t = d.time.getTime();
      return t >= minMs && t <= maxMs;
    });
  });
</script>

{#if windowedGlucoseData.length > 0}
  <div class="py-2">
    <p class="text-xs text-muted-foreground mb-1">Glucose response</p>
    <GlucoseResponseChart
      glucoseData={windowedGlucoseData}
      {centerTime}
      {predictionData}
      {thresholds}
      {label}
      {glucoseUnits}
    />
  </div>
{/if}
