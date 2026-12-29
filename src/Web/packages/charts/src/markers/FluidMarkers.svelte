<script lang="ts">
  import { ChartClipPath, Circle, Group, getChartContext } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { markerKey } from "../keys.js";
  import { markerHover } from "../marker-hover.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const visible = $derived(ctx.legend?.fluid ?? true);
  const markers = $derived(visible ? ctx.view.fluidMarkers : []);
  const y = $derived(ctx.layout.glucose.bottom - 8);
</script>

<ChartClipPath>
  {#each markers as marker, i (markerKey(undefined, marker.time, i))}
    <Group x={chartCtx.xScale(marker.time)} {y} {...markerHover(chartCtx, ctx, marker.time)}>
      <Circle r={4} fill="var(--chart-5)" class="stroke-background" strokeWidth={1.5} />
    </Group>
  {/each}
</ChartClipPath>
