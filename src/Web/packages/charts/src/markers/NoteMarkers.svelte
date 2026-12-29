<script lang="ts">
  import { ChartClipPath, getChartContext } from "layerchart";
  import StickyNote from "@lucide/svelte/icons/sticky-note";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { markerKey } from "../keys.js";
  import type { MarkerClick } from "../marker-click.js";
  import { textMarkerHover } from "../marker-hover.js";

  interface Props {
    onMarkerClick?: MarkerClick;
  }

  let { onMarkerClick }: Props = $props();

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  // On paper nobody can open the text.
  const notes = $derived(ctx.printing ? [] : ctx.view.notes.filter((note) => note.standsAlone));
  const y = $derived(ctx.layout.glucose.top + 12);
</script>

<ChartClipPath>
  {#each notes as note, i (markerKey(note.id, note.time, i))}
    <g
      transform="translate({chartCtx.xScale(note.time)}, {y})"
      data-testid="note-marker"
      class={onMarkerClick ? "cursor-pointer" : ""}
      onclick={onMarkerClick ? () => onMarkerClick(note.id, note.time) : undefined}
      {...textMarkerHover(chartCtx, ctx, note.time)}
    >
      <circle r="10" class="fill-background stroke-muted-foreground" stroke-width="1.5" />
      <foreignObject x="-6" y="-6" width="12" height="12">
        <StickyNote size={12} class="text-foreground" />
      </foreignObject>
    </g>
  {/each}
</ChartClipPath>
