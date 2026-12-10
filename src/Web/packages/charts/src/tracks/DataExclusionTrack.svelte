<script lang="ts">
  import { ChartClipPath, getChartContext } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { markerKey } from "../keys.js";
  import { spansInDomain } from "../view/visible-spans.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const xDomain = $derived(chartCtx.xScale.domain());
  const spans = $derived(spansInDomain(ctx.view.displayDataExclusionSpans, xDomain));
  const lane = $derived(ctx.layout.glucose);
</script>

<!-- The time statistics leave out, shaded down the glucose lane. It draws before the glucose
     track, so the readings stay visible over it. Native SVG: a layerchart mark per span registers
     with the chart (see mark-registration.svelte.test.ts). -->
{#if spans.length > 0}
  <ChartClipPath>
    {#each spans as span, i (markerKey(span.id, span.startTime, i))}
      {@const x0 = chartCtx.xScale(span.displayStart)}
      <rect
        x={x0}
        y={lane.top}
        width={Math.max(chartCtx.xScale(span.displayEnd) - x0, 1)}
        height={lane.bottom - lane.top}
        class="fill-muted-foreground/15 print:fill-muted-foreground/10"
        data-testid="data-exclusion-span"
      />
    {/each}
  </ChartClipPath>
{/if}
