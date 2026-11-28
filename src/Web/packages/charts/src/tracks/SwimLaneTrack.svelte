<script lang="ts">
  import { ChartClipPath, Rect, getChartContext } from "layerchart";
  import PumpModeIcon from "../icons/PumpModeIcon.svelte";
  import ActivityCategoryIcon from "../icons/ActivityCategoryIcon.svelte";
  import { getGlucoseChartContext, markerInk } from "../context.svelte.js";
  import TrackLabel from "./TrackLabel.svelte";
  import { markerKey } from "../keys.js";
  import { spansInDomain } from "../view/visible-spans.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const swimLanePositions = $derived(ctx.layout.swimLanes);
  const xDomain = $derived(chartCtx.xScale.domain());
  const pumpModeSpans = $derived(spansInDomain(ctx.view.displayPumpModeSpans, xDomain));
  const overrideSpans = $derived(spansInDomain(ctx.view.displayOverrideSpans, xDomain));
  const profileSpans = $derived(spansInDomain(ctx.view.displayProfileSpans, xDomain));
  const activitySpans = $derived(spansInDomain(ctx.view.displayActivitySpans, xDomain));
</script>

<!-- Spans are native SVG: a layerchart mark per span registers with the chart
     (see mark-registration.svelte.test.ts). -->

<!-- Pump Mode Swim Lane -->
{#if swimLanePositions.pumpMode.visible}
  {@const lane = swimLanePositions.pumpMode}
  <ChartClipPath>
    <!-- Lane background -->
    <Rect
      x={0}
      y={lane.top}
      width={chartCtx.width}
      height={lane.bottom - lane.top}
      fill="var(--muted)"
      class="opacity-20"
    />
    <!-- Pump mode spans -->
    {#each pumpModeSpans as span, i (markerKey(span.id, span.startTime, i))}
      {@const spanXPos = chartCtx.xScale(span.displayStart)}
      <rect
        x={spanXPos}
        y={lane.top + 1}
        width={chartCtx.xScale(span.displayEnd) - spanXPos}
        height={lane.bottom - lane.top - 2}
        fill={span.color}
        class="opacity-60"
        rx={2}
      />
      <!-- Icon at start of span -->
      <g transform="translate({spanXPos}, {lane.top + (lane.bottom - lane.top) / 2})">
        <foreignObject x="2" y="-6" width="12" height="12">
          <div class="flex items-center justify-center w-full h-full">
            <PumpModeIcon state={span.state ?? ""} size={10} color={markerInk(ctx, span.color)} />
          </div>
        </foreignObject>
      </g>
    {/each}
  </ChartClipPath>
  <TrackLabel label={ctx.labels.mode} top={lane.top} bottom={lane.bottom} lane />
{/if}

<!-- Override Swim Lane -->
{#if swimLanePositions.override.visible}
  {@const lane = swimLanePositions.override}
  <ChartClipPath>
    <!-- Lane background -->
    <Rect
      x={0}
      y={lane.top}
      width={chartCtx.width}
      height={lane.bottom - lane.top}
      fill="var(--muted)"
      class="opacity-20"
    />
    <!-- Override spans -->
    {#each overrideSpans as span, i (markerKey(span.id, span.startTime, i))}
      {@const spanXPos = chartCtx.xScale(span.displayStart)}
      <rect
        x={spanXPos}
        y={lane.top + 1}
        width={chartCtx.xScale(span.displayEnd) - spanXPos}
        height={lane.bottom - lane.top - 2}
        fill={span.color}
        class="opacity-50"
        rx={2}
      />
      <!-- State label -->
      <text
        x={spanXPos + 4}
        y={lane.top + (lane.bottom - lane.top) / 2 + 3}
        dy="-0.355em"
        class="text-4xs fill-foreground font-medium"
      >
        {span.state}
      </text>
    {/each}
  </ChartClipPath>
  <TrackLabel label={ctx.labels.override} top={lane.top} bottom={lane.bottom} lane />
{/if}

<!-- Profile Swim Lane -->
{#if swimLanePositions.profile.visible}
  {@const lane = swimLanePositions.profile}
  <ChartClipPath>
    <!-- Lane background -->
    <Rect
      x={0}
      y={lane.top}
      width={chartCtx.width}
      height={lane.bottom - lane.top}
      fill="var(--muted)"
      class="opacity-20"
    />
    <!-- Profile spans -->
    {#each profileSpans as span, i (markerKey(span.id, span.startTime, i))}
      {@const spanXPos = chartCtx.xScale(span.displayStart)}
      <rect
        x={spanXPos}
        y={lane.top + 1}
        width={chartCtx.xScale(span.displayEnd) - spanXPos}
        height={lane.bottom - lane.top - 2}
        fill={span.color}
        class="opacity-30"
        rx={2}
      />
      <!-- Profile name label -->
      <text
        x={spanXPos + 4}
        y={lane.top + (lane.bottom - lane.top) / 2 + 3}
        dy="-0.355em"
        class="text-4xs fill-foreground font-medium"
      >
        {span.profileName}
      </text>
    {/each}
  </ChartClipPath>
  <TrackLabel label={ctx.labels.profile} top={lane.top} bottom={lane.bottom} lane />
{/if}

<!-- Activity Swim Lane (Sleep, Exercise, Illness, Travel - all in one lane) -->
{#if swimLanePositions.activity?.visible}
  {@const lane = swimLanePositions.activity}
  <ChartClipPath>
    <!-- Lane background -->
    <Rect
      x={0}
      y={lane.top}
      width={chartCtx.width}
      height={lane.bottom - lane.top}
      fill="var(--muted)"
      class="opacity-10"
    />
    <!-- All activity spans rendered in the same lane -->
    {#each activitySpans as span, i (markerKey(span.id, span.startTime, i))}
      {@const spanXPos = chartCtx.xScale(span.displayStart)}
      <rect
        x={spanXPos}
        y={lane.top + 1}
        width={chartCtx.xScale(span.displayEnd) - spanXPos}
        height={lane.bottom - lane.top - 2}
        fill={span.color}
        class="opacity-50"
        rx={2}
      />
      <!-- Icon at start -->
      <g transform="translate({spanXPos}, {lane.top + (lane.bottom - lane.top) / 2})">
        <foreignObject x="2" y="-6" width="12" height="12">
          <div class="flex items-center justify-center w-full h-full">
            <ActivityCategoryIcon kind={span.kind} category={span.category} size={10} color={markerInk(ctx, span.color)} />
          </div>
        </foreignObject>
      </g>
    {/each}
  </ChartClipPath>
  <TrackLabel label={ctx.labels.activity} top={lane.top} bottom={lane.bottom} lane />
{/if}
