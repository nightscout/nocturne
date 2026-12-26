<script lang="ts">
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { Chart, Svg, Spline, Rule, Circle, Axis, ChartClipPath } from "layerchart";
  import { scaleTime, scaleLinear } from "d3-scale";
  import { curveMonotoneX } from "d3";
  import type { PredictionData } from "#lib/api/predictions.remote.js";
  import { time, bgText } from "#lib/utils/formatting.js";
  import { rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import {
    clockTicks,
    glucoseAxisMaxOrFloor,
    highestGlucose,
    isDrawn,
    withRunBreaks,
    type GlucoseThresholds,
  } from "@nocturne/charts/core";
  import { glucoseChartLabels } from "../chart-labels.svelte";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";

  interface GlucoseDataPoint {
    time: Date;
    sgv: number;
    color: string;
    startsRun?: boolean;
    outsideSensorRange?: string;
  }

  interface Props {
    glucoseUnits?: GlucoseUnits;
    glucoseData: GlucoseDataPoint[];
    centerTime: Date;
    predictionData?: PredictionData | null;
    /** Null while the person's are not known: the chart then draws no limits and a neutral line. */
    thresholds: GlucoseThresholds | null;
    label?: string;
  }

  let {
    glucoseData,
    centerTime,
    predictionData = null,
    thresholds,
    label,
    glucoseUnits,
  }: Props = $props();

  const zone = getRecordZone();

  const lineData = $derived(withRunBreaks(glucoseData));

  // Compute x domain from glucose data
  const xDomain = $derived.by((): [Date, Date] => {
    if (glucoseData.length === 0) return [new Date(), new Date()];
    const times = glucoseData.map((d) => d.time.getTime());
    return [new Date(Math.min(...times)), new Date(Math.max(...times))];
  });

  // Filter prediction curves to only points within the x domain
  const predictionCurveData = $derived.by(() => {
    if (!predictionData?.curves.main) return [];
    const xMin = xDomain[0].getTime();
    const xMax = xDomain[1].getTime();
    return predictionData.curves.main
      .filter((p) => p.timestamp >= xMin && p.timestamp <= xMax)
      .map((p) => ({
        time: new Date(p.timestamp),
        sgv: p.value,
      }));
  });

  const yDomain = $derived<[number, number]>([
    0,
    glucoseAxisMaxOrFloor(
      highestGlucose([...glucoseData.map((d) => d.sgv), ...predictionCurveData.map((d) => d.sgv)])
    ),
  ]);

  // Find peak point (highest glucose value)
  const peakPoint = $derived.by(() => {
    if (glucoseData.length === 0) return null;
    return glucoseData.reduce((max, d) => (d.sgv > max.sgv ? d : max));
  });

  // Find nadir point (lowest glucose value)
  const nadirPoint = $derived.by(() => {
    if (glucoseData.length === 0) return null;
    return glucoseData.reduce((min, d) => (d.sgv < min.sgv ? d : min));
  });

  // Only show nadir annotation if it differs from peak
  const showNadir = $derived(
    peakPoint !== null &&
      nadirPoint !== null &&
      peakPoint.time.getTime() !== nadirPoint.time.getTime()
  );
</script>

<div class="h-[200px] w-full">
  <Chart
    data={glucoseData}
    x={(d: GlucoseDataPoint) => d.time}
    y="sgv"
    xScale={scaleTime()}
    xDomain={[xDomain[0], xDomain[1]]}
    yScale={scaleLinear()}
    yDomain={[yDomain[0], yDomain[1]]}
    padding={{ left: 48, bottom: 24, top: 16, right: 16 }}
  >
    {#snippet children({ context })}
      <Svg>
        {#if thresholds}
          <!-- High threshold line -->
          <Rule y={thresholds.high} class="stroke-glucose-high/40" dashArray="4,4" />

          <!-- Low threshold line -->
          <Rule y={thresholds.low} class="stroke-glucose-low/40" dashArray="4,4" />
        {/if}

        <!-- Center time vertical rule -->
        <Rule x={centerTime} class="stroke-muted-foreground/60" dashArray="6,3" />

        <!-- Center time label -->
        {#if label}
          <text
            x={context.xScale(centerTime)}
            y={context.yScale(yDomain[1]) - 4}
            dy="-0.355em"
            text-anchor="middle"
            class="text-2xs fill-muted-foreground"
          >
            {label}
          </text>
        {/if}

        <ChartClipPath>
          <!-- Glucose line -->
          <Spline
            data={lineData}
            x={(d: GlucoseDataPoint) => d.time}
            defined={isDrawn}
            y="sgv"
            class="stroke-2 fill-none {thresholds
              ? 'stroke-glucose-in-range'
              : 'stroke-muted-foreground'}"
            curve={curveMonotoneX}
          />

          <!-- Glucose points: one data-mode Circle for the whole series (single
               mark registration) instead of one <Points> per reading (O(N^2)). -->
          <Circle
            data={glucoseData}
            key={(d: GlucoseDataPoint) => d.time.getTime()}
            cx={(d: GlucoseDataPoint) => d.time}
            cy="sgv"
            r={3}
            fill={(d: GlucoseDataPoint) => d.color}
            class="opacity-90"
          />

          <!-- Prediction curves (main only for mini chart) -->
          {#if predictionData && predictionCurveData.length > 0}
            <Spline
              data={predictionCurveData}
              x={(d: { time: Date; sgv: number }) => d.time}
              y="sgv"
              curve={curveMonotoneX}
              class="stroke-pred-main/60 stroke-1 fill-none"
              stroke-dasharray="4,2"
            />
          {/if}
        </ChartClipPath>

        {#if predictionData?.isEstimate && predictionCurveData.length > 0}
          <text
            x={context.width - 4}
            y={12}
            text-anchor="end"
            class="text-2xs fill-muted-foreground"
            data-testid="forecast-estimate"
          >
            {glucoseChartLabels().forecastEstimate}
          </text>
        {/if}

        <!-- Peak annotation -->
        {#if peakPoint}
          <text
            x={context.xScale(peakPoint.time)}
            y={context.yScale(peakPoint.sgv) - 10}
            dy="-0.355em"
            text-anchor="middle"
            class="text-2xs fill-foreground font-medium"
          >
            {shownGlucose(peakPoint.sgv, rangeSideOf(peakPoint.outsideSensorRange), glucoseUnits)}
          </text>
        {/if}

        <!-- Nadir annotation (only if different from peak) -->
        {#if showNadir && nadirPoint}
          <text
            x={context.xScale(nadirPoint.time)}
            y={context.yScale(nadirPoint.sgv) + 14}
            dy="-0.355em"
            text-anchor="middle"
            class="text-2xs fill-foreground font-medium"
          >
            {shownGlucose(nadirPoint.sgv, rangeSideOf(nadirPoint.outsideSensorRange), glucoseUnits)}
          </text>
        {/if}

        <!-- Left Y-axis with glucose values -->
        <Axis
          placement="left"
          ticks={4}
          format={(v) => bgText(Number(v), glucoseUnits)}
          tickLabelProps={{ class: "text-2xs fill-muted-foreground" }}
        />

        <!-- Bottom X-axis with time labels -->
        <Axis
          placement="bottom"
          ticks={(scale: Parameters<typeof clockTicks>[0]) => clockTicks(scale, 4, zone.current)}
          format={(v) => (v instanceof Date ? time(v, { timeZone: zone.current }) : String(v))}
          tickLabelProps={{ class: "text-2xs fill-muted-foreground" }}
        />
      </Svg>
    {/snippet}
  </Chart>
</div>
