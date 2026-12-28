<script lang="ts">
  /**
   * One local day of glucose plotted against minutes-from-midnight, with detected noise clusters
   * drawn as full-height confidence-coloured annotation bands and hypo nadirs marked. Used both as
   * a compact strip row and, in `detailed` mode, as the expanded zoom view (points + hour axis).
   */
  import { Chart, Svg, Circle, Line, Rect, Spline } from "layerchart";
  import { scaleLinear } from "d3-scale";
  import { curveMonotoneX } from "d3-shape";
  import { ClusterConfidence } from "#lib/api/index.js";
  import {
    dotScale,
    glucoseAxisMax,
    highestGlucose,
    isDrawn,
    loneRunPoints,
    patternClass,
    withRunBreaks,
  } from "@nocturne/charts/core";
  import type { DayBucket } from "./buckets";
  import { tenantChartThresholds } from "#lib/stores/realtime-store.svelte.js";
  import { confidenceKey } from "./format.svelte";
  import HypoMarker from "./HypoMarker.svelte";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    bucket: DayBucket;
    /**
     * Glucose reference thresholds (mg/dL); while neither these nor the tenant's are known, no
     * line.
     */
    thresholds?: { low: number; high: number } | null;
    /** Shared y-axis max so rows are comparable; the day's own when absent. */
    yMax?: number | null;
    /** Expanded view: taller, with reading points and an hour axis. */
    detailed?: boolean;
  }

  let {
    bucket,
    thresholds: suppliedThresholds,
    yMax: suppliedYMax,
    detailed = false,
  }: Props = $props();

  const tenantThresholds = tenantChartThresholds();
  const thresholds = $derived(suppliedThresholds ?? tenantThresholds.current);
  const yMax = $derived(
    suppliedYMax !== undefined
      ? suppliedYMax
      : glucoseAxisMax(highestGlucose(bucket.points.map((p) => p.y)))
  );

  const lineData = $derived(withRunBreaks(bucket.points));

  /** The radius, in pixels, of a reading's dot. */
  const DOT_RADIUS = 1.4;

  const DAY_MINUTES = 1440;

  const yMin = 40;

  // Hour ticks for the detailed axis: 00, 06, 12, 18, 24.
  const hourTicks = [0, 360, 720, 1080, 1440];

  const bandOpacity = (c: ClusterConfidence | undefined) =>
    c === ClusterConfidence.High ? 0.26 : c === ClusterConfidence.Medium ? 0.2 : 0.16;
</script>

{#if yMax !== null}
  <ChartSummary
    text={`Glucose trace for ${bucket.label}, with ${plural(bucket.clusterCount, ["# noise cluster", "# noise clusters"])}.`}
  />
  <Chart
    data={bucket.points}
    x={(d) => d.x}
    y={(d) => d.y}
    xScale={scaleLinear()}
    xDomain={[0, DAY_MINUTES]}
    yScale={scaleLinear()}
    yDomain={[yMin, yMax]}
    padding={{ top: 2, bottom: detailed ? 18 : 2, left: 2, right: 2 }}
  >
    {#snippet children({ context })}
      <Svg>
        <!-- Noise clusters as confidence-coloured bands (behind the trace) -->
        {#each bucket.bands as band, i (i)}
          {@const texture = confidenceKey(band.cluster.confidence)}
          {@const xPx = context.xScale(band.xStart)}
          <!-- Printed textures go opaque; the print opacity keeps the trace legible over a high band. -->
          <Rect
            x={xPx}
            y={0}
            width={Math.max(1, context.xScale(band.xEnd) - xPx)}
            height={context.height}
            fill="var(--{texture})"
            fillOpacity={bandOpacity(band.cluster.confidence)}
            class="{patternClass(texture)} print:opacity-60"
          />
        {/each}

        <!-- Low/high reference lines -->
        {#each thresholds ? [thresholds.low, thresholds.high] : [] as level (level)}
          <Line
            x1={0}
            x2={context.width}
            y1={context.yScale(level)}
            y2={context.yScale(level)}
            class="stroke-muted-foreground/25 [stroke-dasharray:3_2]"
          />
        {/each}

        <!-- Glucose trace -->
        <Spline
          data={lineData}
          defined={isDrawn}
          curve={curveMonotoneX}
          class="fill-none stroke-muted-foreground [stroke-width:1.4]"
        />
        {@const dots = detailed
          ? bucket.points
          : loneRunPoints(
              bucket.points,
              (p) => p.y,
              dotScale(0, DAY_MINUTES * 60_000, context.width, DOT_RADIUS)
            )}
        {#each dots as p, i (i)}
          <Circle
            cx={context.xScale(p.x)}
            cy={context.yScale(p.y)}
            r={DOT_RADIUS}
            class="fill-foreground/60"
          />
        {/each}

        {#if detailed}
          {#each hourTicks as tick (tick)}
            <text
              x={context.xScale(tick)}
              y={context.height + 12}
              text-anchor={tick === 0 ? "start" : tick === 1440 ? "end" : "middle"}
              class="fill-muted-foreground text-2xs"
            >
              {String(tick / 60).padStart(2, "0")}:00
            </text>
          {/each}
        {/if}

        <!-- Hypo nadirs: marker above the lowest post-cluster reading -->
        {#each bucket.hypos as h, i (i)}
          <HypoMarker x={context.xScale(h.x)} y={context.yScale(h.y) - 2} nocturnal={h.nocturnal} />
        {/each}
      </Svg>
    {/snippet}
  </Chart>
{/if}
