<script lang="ts">
  import { ChartClipPath, getChartContext } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { markerKey } from "../keys.js";
  import { spansInDomain } from "../view/visible-spans.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const xDomain = $derived(chartCtx.xScale.domain());
  const targets = $derived(spansInDomain(ctx.view.displayTemporaryTargetSpans, xDomain));

  // The glucose lane's scale gives a value in the chart's y domain, so the
  // chart's own yScale turns it into pixels, as BgCheckMarkers does.
  const y = (mgdl: number) => chartCtx.yScale(ctx.layout.glucose.scale(mgdl));
</script>

<!-- Temporary targets, styled as the therapy timeline draws them over the
     scheduled target; their value and reason are in the tooltip. Each is a
     closed path rather than a rect: a single-value target has no height, and
     SVG draws no rect of height 0, while a path still strokes its outline.
     Native SVG, as the swim lanes are (see mark-registration.svelte.test.ts). -->
{#if targets.length > 0}
  <ChartClipPath>
    {#each targets as target, i (markerKey(target.id, target.startTime, i))}
      {@const x0 = chartCtx.xScale(target.displayStart)}
      {@const x1 = chartCtx.xScale(target.displayEnd)}
      <path
        d="M{x0},{y(target.high)}H{x1}V{y(target.low)}H{x0}Z"
        class="fill-foreground/30 stroke-foreground stroke-1 print:fill-foreground/20"
        data-testid="temporary-target"
      />
    {/each}
  </ChartClipPath>
{/if}
