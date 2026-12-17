<script lang="ts">
  import { ChartClipPath } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import PredictionVisualizations from "./PredictionVisualizations.svelte";

  interface Props {
    /** "line" (default) or Nightscout's hollow "dots". */
    markStyle?: "line" | "dots";
    /** Radius of a forecast dot. */
    dotRadius?: number;
  }

  let { markStyle, dotRadius }: Props = $props();

  const ctx = getGlucoseChartContext();

  const showPredictions = $derived(
    ctx.view.predictionServiceAvailable && ctx.view.predictionData !== null
  );
</script>

{#if ctx.predictions?.show}
<ChartClipPath>
  <PredictionVisualizations
    {showPredictions}
    predictionData={ctx.view.predictionData}
    predictionEnabled={ctx.predictions.enabled}
    predictionDisplayMode={ctx.predictions.displayMode}
    predictionError={ctx.view.predictionError}
    glucoseScale={ctx.layout.glucose.scale}
    glucoseTrackTop={ctx.layout.glucose.top}
    chartXDomain={{
      from: ctx.view.displayDateRange.from,
      to: ctx.view.displayDateRangeWithPredictions.to,
    }}
    glucoseData={ctx.view.glucoseData}
    labels={ctx.labels}
    {markStyle}
    {dotRadius}
  />
</ChartClipPath>
{/if}
