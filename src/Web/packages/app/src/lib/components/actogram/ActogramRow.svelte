<script lang="ts" generics="T extends ActogramPoint">
  import type { Snippet } from "svelte";
  import { Chart, Svg, Spline, Circle, Text, Tooltip } from "layerchart";
  import { scaleTime } from "d3-scale";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { timeScale } from "#lib/components/charts/scale-guards.js";
  import { curveMonotoneX } from "d3";
  import {
    glucoseAxisMax,
    dotScale,
    isDrawn,
    loneRunPoints,
    withRunBreaks,
    type ChartThresholds,
  } from "@nocturne/charts/core";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { time } from "#lib/utils/formatting.js";
  import { shownGlucoseWithUnit } from "#lib/utils/shown-glucose.svelte.js";
  import { dashClass } from "@nocturne/charts/core";
  import {
    MS_PER_HOUR,
    HOURS_PER_ROW,
    findNearestPoint,
    hasShiftedHourMarks,
    hourMarksOf,
    resolveTooltipTime,
    type ActogramDay,
    type ActogramPoint,
    type ActogramRowContext,
    type ActogramTooltipData,
    type GlucosePoint,
    type RowDataPoint,
    resolveTargetRange,
    formatActogramDay,
  } from "./actogram";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    day: ActogramDay;
    data: RowDataPoint<T>[];
    bgData: RowDataPoint<GlucosePoint>[];
    thresholds: ChartThresholds | undefined;
    glucoseMax?: number | null;
    height: number;
    row: Snippet<[ActogramRowContext<T>]>;
    tooltipValue?: Snippet<[{ point: T; day: ActogramDay }]>;
  }

  let { day, data, bgData, thresholds, glucoseMax, height, row, tooltipValue }: Props = $props();

  const glucoseYMax = $derived(glucoseAxisMax(glucoseMax));

  // X domain: 0–48 hours from day start; the dimmed half starts where the served day ends.
  const dayStart = $derived(new Date(day.startMills));
  const xDomainEnd = $derived(new Date(day.startMills + HOURS_PER_ROW * MS_PER_HOUR));
  const midpoint = $derived(new Date(day.endMills));
  const shiftedHourMarks = $derived(hasShiftedHourMarks(day));

  // Map RowDataPoints to chart-plottable objects for BG overlay
  const bgChartData = $derived(
    bgData
      .toSorted((a, b) => a.hoursFromStart - b.hoursFromStart)
      .map((d) => ({
        time: new Date(day.startMills + d.hoursFromStart * MS_PER_HOUR),
        sgv: d.point.sgv,
        color: d.point.color,
        startsRun: d.point.startsRun,
      }))
  );
  const lineData = $derived(withRunBreaks(bgChartData));

  /** The radius, in pixels, of the dot of a run too short for a line on paper. */
  const LONE_DOT_RADIUS = 1.5;
</script>

<div class="h-(--row-h)" style:--row-h="{height}px">
  <ChartSummary
    text={`${formatActogramDay(day)}: ${plural(data.length, ["# mark", "# marks"])} and ${plural(bgData.length, ["# glucose reading", "# glucose readings"])}.`}
  />
  <Chart
    data={bgChartData}
    x="time"
    y="sgv"
    xScale={scaleTime()}
    xDomain={[dayStart, xDomainEnd]}
    yDomain={glucoseYMax === null ? undefined : [0, glucoseYMax]}
    padding={{ left: 0, top: 0, bottom: 0, right: 0 }}
    tooltipContext={{ mode: "manual" }}
  >
    {#snippet children({ context })}
      {@const rowContext: ActogramRowContext<T> = {
        xScale: timeScale(context.xScale),
        width: context.width,
        height: context.height,
        data,
        day,
      }}
      <Svg>
        <!-- Consumer's snippet renders first (bottom layer) -->
        {@render row(rowContext)}

        <!-- BG overlay line (middle layer) -->
        {#if bgChartData.length > 0 && thresholds && glucoseYMax !== null}
          {@const target = resolveTargetRange(thresholds)}
          <!-- The dots' range colour is lost in black and white; these limits carry it instead. -->
          {#each target ? [target.low, target.high] : [] as limit, index (index)}
            <line
              data-testid="actogram-target-limit"
              x1={0}
              x2={context.width}
              y1={context.yScale(limit)}
              y2={context.yScale(limit)}
              stroke="var(--muted-foreground)"
              stroke-width={0.5}
              stroke-opacity={0.7}
              class="hidden [.chart-patterns-on_&]:inline {dashClass('target-range-limit')}"
            />
          {/each}
          <Spline
            data={lineData}
            x={(d) => d.time}
            defined={isDrawn}
            y={(d) => d.sgv}
            curve={curveMonotoneX}
            class="stroke-muted-foreground/50 fill-none print:stroke-muted-foreground"
            strokeWidth={1.5}
          />
          <!-- Paper drops the dots: their range colour prints as grey, and grey
             dots read as the row's own marks. The target limits carry range. A run too
             short for a line keeps one there, in the ink of the line.
             One data-mode Circle for the whole row, not a Circle per reading:
             each layerchart mark registers with the chart and every
             registration re-runs the chart's mark deriveds, so N points cost
             O(N^2). Data mode renders all points from a single mark. -->
          <Circle
            data-testid="actogram-glucose-reading"
            data={bgChartData}
            key={(d) => d.time}
            cx={(d) => d.time}
            cy={(d) => d.sgv}
            r={2}
            fill={(d) => d.color}
            class="opacity-80 print:hidden"
          />
          {@const loneRuns = loneRunPoints(
            bgChartData,
            (d) => d.sgv,
            dotScale(dayStart, xDomainEnd, context.width, LONE_DOT_RADIUS)
          )}
          {#if loneRuns.length > 0}
            <Circle
              data-testid="actogram-lone-reading"
              data={loneRuns}
              key={(d) => d.time}
              cx={(d) => d.time}
              cy={(d) => d.sgv}
              r={LONE_DOT_RADIUS}
              class="hidden fill-muted-foreground print:inline"
            />
          {/if}
        {/if}

        <!-- Dimming overlay for the extended (24–48h) half (top layer) -->
        <rect
          data-testid="actogram-dim-boundary"
          x={context.xScale(midpoint)}
          y={0}
          width={context.xScale(xDomainEnd) - context.xScale(midpoint)}
          height={context.height}
          fill="var(--background)"
          opacity={0.6}
        />

        <!-- The shared header sits on an even spacing, so a row a DST change shifted names its own hours. -->
        {#if shiftedHourMarks}
          {#each hourMarksOf(day) as mark, index (index)}
            <Text
              data-testid="actogram-hour-mark"
              value="{mark.hour}h"
              x={context.xScale(new Date(mark.mills))}
              y={1}
              textAnchor={index === 0 ? "start" : "middle"}
              verticalAnchor="start"
              class="fill-muted-foreground text-2xs"
            />
          {/each}
        {/if}

        <!-- Interaction overlay for tooltip (topmost layer) -->
        <rect
          role="presentation"
          x={0}
          y={0}
          width={context.width}
          height={context.height}
          fill="transparent"
          onpointermove={(e) => {
            const svgRect = e.currentTarget.closest("svg")?.getBoundingClientRect();
            if (!svgRect) return;
            const localX = e.clientX - svgRect.left;
            const time = rowContext.xScale.invert(localX);
            const hoursFromStart = (time.getTime() - day.startMills) / MS_PER_HOUR;
            const nearestBg = findNearestPoint(bgData, hoursFromStart);
            const nearestData = findNearestPoint(data, hoursFromStart);
            context.tooltip?.show(e, {
              time,
              bgPoint: nearestBg,
              dataPoint: nearestData,
            } satisfies ActogramTooltipData<T>);
          }}
          onpointerleave={() => context.tooltip?.hide()}
        />
      </Svg>

      <Tooltip.Root class="print:hidden rounded-lg border border-border px-2.5 py-1.5 shadow-xl">
        {#snippet children({ data: tooltipData })}
          {@const d: ActogramTooltipData<T> | undefined = tooltipData}
          {#if d}
            <div class="space-y-1 text-xs">
              <div class="font-medium tabular-nums">
                {time(resolveTooltipTime(d), { timeZone: reportTimeZone() })}
              </div>
              {#if d.bgPoint}
                <div class="flex items-center gap-1.5">
                  <div
                    class="size-2 rounded-full bg-(--dot) color-key"
                    style:--dot={d.bgPoint.point.color}
                  ></div>
                  <span class="text-muted-foreground">Glucose</span>
                  <span class="ml-auto font-mono font-medium tabular-nums">
                    {shownGlucoseWithUnit(d.bgPoint.point.sgv, d.bgPoint.point.outsideSensorRange)}
                  </span>
                </div>
              {/if}
              {#if d.dataPoint && tooltipValue}
                <div class="flex items-center gap-1.5">
                  {@render tooltipValue({ point: d.dataPoint.point, day })}
                </div>
              {/if}
            </div>
          {/if}
        {/snippet}
      </Tooltip.Root>
    {/snippet}
  </Chart>
</div>
