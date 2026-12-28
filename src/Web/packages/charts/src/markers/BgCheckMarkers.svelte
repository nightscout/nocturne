<script lang="ts">
  import { ChartClipPath, getChartContext } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { getGlucoseColor } from "../colors.js";
  import { markerKey } from "../keys.js";
  import type { MarkerClick } from "../marker-click.js";
  import { markerHover } from "../marker-hover.js";

  interface Props {
    /**
     * Outline each diamond in the foreground colour instead of cutting it out of the chart, for a
     * chart that draws highlighted stretches behind it, where the cut-out shows as a white edge.
     */
    outlined?: boolean;
    onMarkerClick?: MarkerClick;
  }

  let { outlined = false, onMarkerClick }: Props = $props();

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const markers = $derived(ctx.view.bgCheckMarkers);
  const thresholds = $derived(ctx.view.thresholds);
  const glucoseScale = $derived(ctx.layout.glucose.scale);
</script>

{#if markers.length > 0}
  <ChartClipPath>
    {#each markers as marker, i (markerKey(marker.treatmentId, marker.time, i))}
      {@const xPos = chartCtx.xScale(marker.time)}
      {@const yPos = chartCtx.yScale(glucoseScale(marker.glucose))}
      {@const color = getGlucoseColor(marker.glucose, thresholds)}
      {@const { recordId, time } = marker}
      {@const handleClick =
        recordId && onMarkerClick ? () => onMarkerClick(recordId, time) : undefined}
      <!-- Diamond marker for fingerprick BG readings -->
      <!-- svelte-ignore a11y_click_events_have_key_events -->
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <g
        transform="translate({xPos}, {yPos})"
        onclick={handleClick}
        class={handleClick ? "cursor-pointer" : ""}
        {...markerHover(chartCtx, ctx, marker.time)}
      >
        <polygon
          points="0,-7 7,0 0,7 -7,0"
          fill={color}
          class={outlined ? "stroke-foreground" : "stroke-background"}
          stroke-width={outlined ? 1.5 : 2}
        />
      </g>
    {/each}
  </ChartClipPath>
{/if}
