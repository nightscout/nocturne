<script lang="ts">
  import type { Snippet } from "svelte";
  import { ChartClipPath, Rect, getChartContext } from "layerchart";
  import PumpModeIcon from "../icons/PumpModeIcon.svelte";
  import ActivityCategoryIcon from "../icons/ActivityCategoryIcon.svelte";
  import { getGlucoseChartContext, markerInk } from "../context.svelte.js";
  import TrackLabel from "./TrackLabel.svelte";
  import { markerKey } from "../keys.js";
  import type { DisplaySpan } from "../view/chart-data-view.svelte.js";
  import type { SwimLanePosition } from "../view/track-layout.js";
  import { spansInDomain } from "../view/visible-spans.js";
  import { profileSpanName } from "../view/profile-activation.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const swimLanePositions = $derived(ctx.layout.swimLanes);
  const xDomain = $derived(chartCtx.xScale.domain());
</script>

{#snippet lane(
  position: SwimLanePosition,
  spans: readonly DisplaySpan[],
  label: string,
  backgroundClass: string,
  spanClass: string,
  start: Snippet<[DisplaySpan, number, number]>
)}
  <ChartClipPath>
    <Rect
      x={0}
      y={position.top}
      width={chartCtx.width}
      height={position.bottom - position.top}
      fill="var(--muted)"
      class={backgroundClass}
    />
    {#each spansInDomain(spans, xDomain) as span, i (markerKey(span.id, span.startTime, i))}
      {@const spanXPos = chartCtx.xScale(span.displayStart)}
      <!-- Native SVG: a layerchart mark per span registers with the chart (see mark-registration.svelte.test.ts). -->
      <rect
        x={spanXPos}
        y={position.top + 1}
        width={chartCtx.xScale(span.displayEnd) - spanXPos}
        height={position.bottom - position.top - 2}
        fill={span.color}
        class={spanClass}
        rx={2}
      />
      {@render start(span, spanXPos, position.top + (position.bottom - position.top) / 2)}
    {/each}
  </ChartClipPath>
  <TrackLabel {label} top={position.top} bottom={position.bottom} lane />
{/snippet}

{#snippet iconStart(x: number, y: number, glyph: Snippet)}
  <g transform="translate({x}, {y})">
    <foreignObject x="2" y="-6" width="12" height="12">
      <div class="flex items-center justify-center w-full h-full">
        {@render glyph()}
      </div>
    </foreignObject>
  </g>
{/snippet}

{#snippet textStart(x: number, y: number, value: string | undefined)}
  <text x={x + 4} y={y + 3} dy="-0.355em" class="text-4xs fill-foreground font-medium">
    {value}
  </text>
{/snippet}

{#snippet pumpModeStart(span: DisplaySpan, x: number, y: number)}
  {#snippet glyph()}
    <PumpModeIcon state={span.state ?? ""} size={10} color={markerInk(ctx, span.color)} />
  {/snippet}
  {@render iconStart(x, y, glyph)}
{/snippet}

{#snippet overrideStart(span: DisplaySpan, x: number, y: number)}
  {@render textStart(x, y, span.state && ctx.labels.spanState(span.state))}
{/snippet}

{#snippet profileStart(span: DisplaySpan, x: number, y: number)}
  {@render textStart(x, y, profileSpanName(span, ctx.format.locale))}
{/snippet}

{#snippet activityStart(span: DisplaySpan, x: number, y: number)}
  {#snippet glyph()}
    <ActivityCategoryIcon
      kind={span.kind}
      category={span.category}
      size={10}
      color={markerInk(ctx, span.color)}
    />
  {/snippet}
  {@render iconStart(x, y, glyph)}
{/snippet}

{#if swimLanePositions.pumpMode.visible}
  {@render lane(
    swimLanePositions.pumpMode,
    ctx.view.displayPumpModeSpans,
    ctx.labels.mode,
    "opacity-20",
    "opacity-60",
    pumpModeStart
  )}
{/if}

{#if swimLanePositions.override.visible}
  {@render lane(
    swimLanePositions.override,
    ctx.view.displayOverrideSpans,
    ctx.labels.override,
    "opacity-20",
    "opacity-50",
    overrideStart
  )}
{/if}

{#if swimLanePositions.profile.visible}
  {@render lane(
    swimLanePositions.profile,
    ctx.view.displayProfileSpans,
    ctx.labels.profile,
    "opacity-20",
    "opacity-30",
    profileStart
  )}
{/if}

<!-- Sleep, exercise, illness and travel share the one activity lane. -->
{#if swimLanePositions.activity?.visible}
  {@render lane(
    swimLanePositions.activity,
    ctx.view.displayActivitySpans,
    ctx.labels.activity,
    "opacity-10",
    "opacity-50",
    activityStart
  )}
{/if}
