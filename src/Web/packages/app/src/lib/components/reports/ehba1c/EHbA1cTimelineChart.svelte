<script lang="ts">
  import type { Snippet } from "svelte";
  import { SvelteMap } from "svelte/reactivity";
  import {
    Chart,
    Svg,
    Axis,
    Spline,
    Rule,
    Text,
    LinearGradient,
    BrushContext,
    ChartClipPath,
    Highlight,
    type BrushState,
    type ChartState,
  } from "layerchart";
  import { scaleTime, scaleLinear } from "d3-scale";
  import { curveMonotoneX, line, timeDay } from "d3";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import { Button } from "#lib/components/ui/button/index.js";
  import { formatLongDate, formatShortDate } from "#lib/utils/formatting.js";

  export type TimelinePoint = { date: Date; displayValue: number };
  export type LabPoint = { id?: string; date: Date; displayValue: number; title: string };
  /**
   * A zone boundary: values above `value` belong to the next zone up. `above` and `below` name the
   * zones on each side of it.
   */
  export type ZoneBoundary = { key: string; value: number; above: string; below: string };
  export type Zone = { key: string; color: string };

  interface Props {
    data: TimelinePoint[];
    labPoints: LabPoint[];
    /** Low to high: the boundaries between `zones`, so one fewer than zones. */
    boundaries: ZoneBoundary[];
    /** Low to high. */
    zones: Zone[];
    yDomain: [number, number];
    /** The visible period; null shows all of it. */
    zoom: [Date, Date] | null;
    onZoom: (domain: [Date, Date] | null) => void;
    tooltip: Snippet<[ChartState<TimelinePoint>]>;
  }

  let { data, labPoints, boundaries, zones, yDomain, zoom, onZoom, tooltip }: Props = $props();

  const DAY_MS = 24 * 60 * 60 * 1000;

  const fullDomain = $derived.by((): [Date, Date] => {
    const dates = [...data, ...labPoints].map((point) => point.date.getTime());
    if (dates.length === 0) return [new Date(), new Date()];
    return [new Date(Math.min(...dates) - DAY_MS / 2), new Date(Math.max(...dates) + DAY_MS / 2)];
  });
  const xDomain = $derived(zoom ?? fullDomain);
  const hoverData = $derived.by(() => {
    const rows = new SvelteMap(data.map((point) => [point.date.getTime(), point]));
    for (const point of labPoints) {
      if (!rows.has(point.date.getTime())) rows.set(point.date.getTime(), point);
    }
    return [...rows.values()]
      .filter((point) => point.date >= xDomain[0] && point.date <= xDomain[1])
      .sort((a, b) => a.date.getTime() - b.date.getTime());
  });

  /**
   * Stops for a vertical gradient in plot pixels: offset 0 is the top of the plot. Zones are low to
   * high, so they run bottom to top.
   */
  function lineStops(yScale: (v: number) => number, height: number): [number, string][] {
    if (height <= 0 || zones.length === 0) return [];
    const offset = (v: number) => Math.max(0, Math.min(1, yScale(v) / height));
    const stops: [number, string][] = [];
    for (let i = zones.length - 1; i >= 0; i--) {
      const top = i === zones.length - 1 ? 0 : offset(boundaries[i].value);
      const bottom = i === 0 ? 1 : offset(boundaries[i - 1].value);
      stops.push([top, zones[i].color], [bottom, zones[i].color]);
    }
    return stops;
  }

  function zoneAbove(index: number): string {
    return zones[index + 1]?.color ?? "var(--muted-foreground)";
  }

  /** Each end on its nearest whole local day, so moving a period keeps the number of its days. */
  function brushedPeriod(start: Date, end: Date): [Date, Date] | null {
    const from = timeDay.round(start);
    const to = new Date(timeDay.floor(end).getTime() + DAY_MS / 2);
    return from.getTime() < to.getTime() ? [from, to] : null;
  }

  function coversAll([from, to]: [Date, Date]): boolean {
    return (
      from.getTime() <= fullDomain[0].getTime() + DAY_MS / 2 &&
      to.getTime() >= fullDomain[1].getTime() - DAY_MS / 2
    );
  }

  function sameDates(a: [Date, Date] | null, b: [Date, Date] | null): boolean {
    return a?.[0].getTime() === b?.[0].getTime() && a?.[1].getTime() === b?.[1].getTime();
  }

  let brush = $state<BrushState>();
  let dragging = false;

  /**
   * Applies what the brush now selects, then puts the brush on what was applied. A selection too
   * short to hold a day keeps the zoom it had. A click ends a brush too, and must not report the
   * dates of a picked preset as if they were dragged.
   */
  function commit(x: Array<number | Date | string | null>) {
    const [start, end] = x;
    const period =
      start == null || end == null
        ? fullDomain
        : (brushedPeriod(new Date(start), new Date(end)) ?? zoom);
    const next = period && coversAll(period) ? null : period;
    if (!sameDates(next, zoom)) onZoom(next);
    brush?.syncFromExternal(next ?? fullDomain, undefined);
  }

  /**
   * A double-click on the strip fills the brush and reports nothing. LayerChart's handler runs
   * after this one.
   */
  function afterDoubleClick() {
    setTimeout(() => brush && commit(brush.x));
  }

  /** Past half a year the ticks name the year too, since a month then recurs along the axis. */
  function tickFormat(v: unknown): string {
    if (!(v instanceof Date)) return String(v);
    return formatShortDate(v, xDomain[1].getTime() - xDomain[0].getTime() > 180 * DAY_MS);
  }

  const padding = { top: 8, right: 8, bottom: 24, left: 40 };
</script>

<div class="space-y-2">
  <div class="h-[320px] w-full @md:h-[400px]" data-testid="ehba1c-chart">
    <Chart
      data={hoverData}
      x="date"
      y="displayValue"
      xScale={scaleTime()}
      {xDomain}
      yScale={scaleLinear()}
      {yDomain}
      {padding}
      tooltipContext={{ mode: "bisect-x" }}
    >
      {#snippet children({ context })}
        {@const stops = lineStops(context.yScale, context.height)}
        <Svg>
          <Axis
            placement="left"
            ticks={5}
            tickLabelProps={{ class: "text-xs fill-muted-foreground", fontSize: 12 }}
          />
          <Axis
            placement="bottom"
            ticks={6}
            format={tickFormat}
            tickOcclusion
            tickLabelProps={{ class: "text-xs fill-muted-foreground", fontSize: 12 }}
          />

          {#each boundaries as boundary, i (boundary.key)}
            {#if boundary.value > yDomain[0] && boundary.value < yDomain[1]}
              <Rule
                y={boundary.value}
                stroke={zoneAbove(i)}
                class="stroke-2 opacity-80"
                dashArray="6 4"
                data-testid="ehba1c-boundary"
              />
              <Text
                x={context.width - 4}
                y={context.yScale(boundary.value) - 4}
                value={boundary.above}
                textAnchor="end"
                verticalAnchor="end"
                class="text-2xs fill-muted-foreground"
                data-testid="ehba1c-boundary-above"
              />
              <Text
                x={context.width - 4}
                y={context.yScale(boundary.value) + 4}
                value={boundary.below}
                textAnchor="end"
                verticalAnchor="start"
                class="text-2xs fill-muted-foreground"
                data-testid="ehba1c-boundary-below"
              />
            {/if}
          {/each}

          <!-- Clip to the plot, so a zoomed line does not run over the axes. -->
          <ChartClipPath>
            <LinearGradient
              {stops}
              units="userSpaceOnUse"
              vertical
              y1="0"
              y2={String(context.height)}
            >
              {#snippet children({ gradient })}
                <!-- A native path keeps clipped spline points out of LayerChart's hover registry. -->
                <path
                  d={
                    line<TimelinePoint>()
                      .x((point) => context.xScale(point.date))
                      .y((point) => context.yScale(point.displayValue))
                      .curve(curveMonotoneX)(data) ?? undefined
                  }
                  stroke={gradient}
                  class="stroke-3 fill-none"
                  stroke-linecap="round"
                  data-testid="ehba1c-line"
                />
              {/snippet}
            </LinearGradient>
          </ChartClipPath>
          {#each
            labPoints.filter(
              (point) => point.date >= xDomain[0] && point.date <= xDomain[1]
            ) as point (point.id ?? point.date.getTime())
          }
            {@const px = context.xScale(point.date)}
            {@const py = context.yScale(point.displayValue)}
            <polygon
              data-testid="lab-marker"
              points="{px},{py - 7} {px - 6},{py + 5} {px + 6},{py + 5}"
              class="fill-foreground stroke-background"
              stroke-width="1"
              pointer-events="none"
            >
              <title>{point.title}</title>
            </polygon>
          {/each}

          <Highlight
            lines={{ class: "stroke-muted-foreground/50" }}
            points={{ class: "fill-foreground stroke-background" }}
          />
        </Svg>

        {@render tooltip(context)}
      {/snippet}
    </Chart>
  </div>

  {#if data.length > 1}
    <div
      class="h-[64px] w-full print:hidden"
      data-testid="ehba1c-overview"
      ondblclickcapture={afterDoubleClick}
    >
      <Chart
        {data}
        x="date"
        y="displayValue"
        xScale={scaleTime()}
        xDomain={fullDomain}
        yScale={scaleLinear()}
        {yDomain}
        padding={{ top: 4, right: padding.right, bottom: 4, left: padding.left }}
      >
        {#snippet children({ context })}
          {@const stops = lineStops(context.yScale, context.height)}
          <Svg>
            <LinearGradient
              {stops}
              units="userSpaceOnUse"
              vertical
              y1="0"
              y2={String(context.height)}
            >
              {#snippet children({ gradient })}
                <Spline
                  {data}
                  x="date"
                  y="displayValue"
                  curve={curveMonotoneX}
                  stroke={gradient}
                  class="stroke-2 fill-none"
                />
              {/snippet}
            </LinearGradient>
          </Svg>
          <BrushContext
            axis="x"
            x={zoom ?? fullDomain}
            bind:state={brush}
            onBrushStart={() => (dragging = true)}
            onChange={(e) => {
              if (!dragging) commit(e.brush.x);
            }}
            onBrushEnd={(e) => {
              dragging = false;
              commit(e.brush.x);
            }}
            classes={{
              range: "bg-primary/20 border border-primary/40 rounded",
              handle: "bg-primary/60 hover:bg-primary/80 rounded-sm",
            }}
          />
        {/snippet}
      </Chart>
    </div>
  {/if}

  {#if zoom}
    <div class="flex flex-wrap items-center justify-center gap-2 text-xs text-muted-foreground">
      <span>Showing {formatLongDate(zoom[0])} to {formatLongDate(zoom[1])}</span>
      <Button
        class="print:hidden"
        variant="link"
        size="xs"
        onclick={() => onZoom(null)}
        data-testid="ehba1c-reset-zoom"
      >
        <RotateCcw size={10} />
        Reset zoom
      </Button>
    </div>
  {:else if data.length > 1}
    <p class="text-center text-xs text-muted-foreground print:hidden">
      Drag across the strip to select a period.
    </p>
  {/if}
</div>
