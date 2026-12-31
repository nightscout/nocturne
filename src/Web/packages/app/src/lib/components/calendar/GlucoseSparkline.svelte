<script lang="ts">
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { appChartContext } from "#lib/components/dashboard/glucose-chart/app-chart-context.svelte.js";
  /**
   * Tiny glucose curve for embedding in calendar day cells. Uses the shared GlucoseTrack component
   * with threshold-coloured line and deviation-fill area, so the curve picks up the same visual
   * contract as the dashboard chart (red below low, in-range with no fill, red above high).
   *
   * Pure visual — no button, no click handling — so callers can wrap it in whatever interactive
   * element they need without nested-button HTML.
   */
  import { Axis, Chart, Rect, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import { partialView, setGlucoseChartContext } from "@nocturne/charts";
  import { computeTrackLayout, glucoseAxisMax, highestGlucose } from "@nocturne/charts/core";
  import { GlucoseTrack, ThresholdRules } from "@nocturne/charts";
  import { ChartAreaMode, ChartColorMode, type ChartThresholdsDto } from "@nocturne/api-client";
  import { resolveChartThresholds } from "@nocturne/charts/core";
  import { tenantChartThresholds } from "#lib/stores/realtime-store.svelte.js";
  import type { SparklineEntry } from "#lib/components/calendar/sparkline-entry.js";
  import { hourLabel } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    /** Glucose entries for the day */
    entries: SparklineEntry[];
    /**
     * The calendar day in Unix milliseconds: its start and its exclusive end, the next local
     * midnight
     */
    day?: { startMills: number; endMills: number };
    /**
     * Overrides the realtime store's tenant thresholds. While neither is known the trace draws in
     * one neutral colour, with no range and no threshold lines.
     */
    thresholds?: ChartThresholdsDto | null;
    /**
     * The top of the glucose axis in mg/dL, for a parent that draws several of these on one scale.
     * Absent, it is `glucoseAxisMax` over `entries` and the very-high cut.
     */
    ceiling?: number | null;
    /**
     * Adds the glucose axis, the time axis and the threshold lines, for a trace read on its own
     * rather than as a thumbnail.
     */
    detailed?: boolean;
    /** Shades the range from the low to the high threshold behind the trace. */
    rangeBand?: boolean;
  }

  let {
    entries,
    day,
    thresholds: supplied,
    ceiling,
    detailed = false,
    rangeBand = false,
  }: Props = $props();

  const tenantThresholds = tenantChartThresholds();
  const thresholds = $derived(
    supplied ? resolveChartThresholds(supplied) : tenantThresholds.current
  );

  const glucoseData = $derived(
    entries
      .filter((e) => e.mgdl > 0)
      .map((e) => ({ time: new Date(e.mills), sgv: e.mgdl, startsRun: e.startsRun, color: "" }))
      .sort((a, b) => a.time.getTime() - b.time.getTime())
  );

  // Snap the x-domain to the calendar day, not the first/last reading.
  // Sparse days should show gaps instead of stretching partial data.
  const xDomain = $derived.by((): [Date, Date] | undefined => {
    if (day) return [new Date(day.startMills), new Date(day.endMills - 1)];

    if (entries.length === 0) return undefined;
    const ref = new Date(entries[0].mills);
    const y = ref.getFullYear();
    const m = ref.getMonth();
    const d = ref.getDate();
    return [new Date(y, m, d, 0, 0, 0, 0), new Date(y, m, d, 23, 59, 59, 999)];
  });

  let chartHeight = $state(0);

  // GlucoseTrack reads only the glucose series and `thresholds`. The entries carry no quality,
  // so none is drawn as invalid.
  const engineStub = partialView({
    get glucoseData() {
      return glucoseData;
    },
    invalidGlucoseData: [],
    get thresholds() {
      return thresholds;
    },
  });

  const glucoseYMax = $derived(
    ceiling !== undefined
      ? ceiling
      : glucoseAxisMax(highestGlucose(glucoseData.map((p) => p.sgv)), thresholds?.veryHigh)
  );

  const layout = $derived(
    glucoseYMax === null
      ? null
      : computeTrackLayout(
          chartHeight,
          glucoseYMax,
          undefined,
          undefined,
          { basal: false, iob: false, cob: false },
          { pumpMode: false, override: false, profile: false, activity: false },
          undefined
        )
  );

  setGlucoseChartContext(
    appChartContext({
      get view() {
        return engineStub;
      },
      get layout() {
        if (layout === null) {
          throw new Error("The sparkline has no layout without readings");
        }
        return layout;
      },
    })
  );
</script>

{#if entries.length > 0 && xDomain && glucoseYMax !== null && layout}
  <div class="h-full w-full">
    <ChartSummary
      text={`Glucose trace of ${plural(entries.length, ["# reading", "# readings"])}.`}
    />
    <Chart
      data={glucoseData}
      x={(d) => d.time}
      y={(d) => d.sgv}
      xScale={scaleTime()}
      {xDomain}
      yDomain={[0, glucoseYMax]}
      padding={
        detailed
          ? { top: 8, bottom: 20, left: 32, right: 8 }
          : { top: 1, bottom: 1, left: 1, right: 1 }
      }
    >
      {#snippet children({ context })}
        {((chartHeight = context.height), "")}
        <Svg>
          {#if chartHeight > 0}
            {#if rangeBand && thresholds}
              {@const top = context.yScale(layout.glucose.scale(thresholds.high))}
              <Rect
                x={0}
                y={top}
                width={context.width}
                height={context.yScale(layout.glucose.scale(thresholds.low)) - top}
                class="fill-glucose-in-range/15"
                data-testid="sparkline-range-band"
              />
            {/if}
            {#if detailed}
              <ThresholdRules />
            {/if}
            <GlucoseTrack
              lineColorMode={ChartColorMode.Threshold}
              areaMode={ChartAreaMode.Deviation}
              showAxis={detailed}
              showPoints={false}
            />
          {/if}
          {#if detailed}
            <Axis
              placement="bottom"
              ticks={4}
              format={(v) => (v instanceof Date ? hourLabel(v) : String(v))}
              tickOcclusion
              tickLabelProps={{ class: "text-xs fill-muted-foreground" }}
            />
          {/if}
        </Svg>
      {/snippet}
    </Chart>
  </div>
{/if}
