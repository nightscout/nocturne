<script lang="ts">
  import { appChartContext } from "../app-chart-context.svelte";
  import { Chart, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import { GlucoseTrack } from "@nocturne/charts";
  import { partialView, setGlucoseChartContext } from "@nocturne/charts";
  import { computeTrackLayout } from "@nocturne/charts/core";
  import type { AreaMode, GlucosePoint, LineColorMode } from "@nocturne/charts";

  interface Props {
    glucoseData?: GlucosePoint[];
    invalidGlucoseData?: GlucosePoint[];
    showAxis?: boolean;
    showPoints?: boolean;
    areaMode?: AreaMode;
    lineColorMode?: LineColorMode;
    lineColor?: string;
    pointColorMode?: LineColorMode;
    pointColor?: string;
    areaOpacity?: number;
    visibleOnly?: boolean;
    /** The first to the last reading when omitted. */
    xDomain?: [Date, Date];
    width?: number;
    height?: number;
  }

  const baseTime = new Date("2026-01-01T12:00:00Z").getTime();
  const defaultData: GlucosePoint[] = [
    { time: new Date(baseTime), sgv: 60, color: "var(--glucose-low)" },
    {
      time: new Date(baseTime + 5 * 60 * 1000),
      sgv: 120,
      color: "var(--glucose-in-range)",
    },
    {
      time: new Date(baseTime + 10 * 60 * 1000),
      sgv: 220,
      color: "var(--glucose-high)",
    },
  ];

  let {
    glucoseData = defaultData,
    invalidGlucoseData = [],
    // Default to false so test assertions over the rendered DOM don't have to
    // account for the axis tick `<text>`/`<line>` elements. Component default
    // is true; tests opt back in by passing showAxis explicitly.
    showAxis = false,
    showPoints,
    areaMode = "off",
    lineColorMode = "threshold",
    lineColor,
    pointColorMode,
    pointColor,
    areaOpacity,
    visibleOnly = false,
    xDomain: xDomainProp,
    width = 400,
    height = 300,
  }: Props = $props();

  const thresholds = {
    low: 70,
    high: 180,
    veryLow: 55,
    veryHigh: 250,
    targetLow: null,
    targetHigh: null,
  };

  // Minimal stub of ChartDataView — GlucoseTrack only reads the glucose series
  // and `thresholds` from the engine (other fields like `width`/`height` come
  // from layerchart's own context, not the engine).
  const engineStub = partialView({
    get glucoseData() {
      return glucoseData;
    },
    get invalidGlucoseData() {
      return invalidGlucoseData;
    },
    thresholds,
  });

  const glucoseYMax = 400;

  const layout = $derived(
    computeTrackLayout(
      height,
      glucoseYMax,
      1,
      1,
      { basal: false, iob: false, cob: false },
      { pumpMode: false, override: false, profile: false, activity: false },
      0
    )
  );

  const ctx = appChartContext({
    get view() {
      return engineStub;
    },
    get layout() {
      return layout;
    },
  });
  setGlucoseChartContext(ctx);

  const xDomain = $derived<[Date, Date]>(
    xDomainProp ?? [
      glucoseData[0]?.time ?? new Date(baseTime),
      glucoseData[glucoseData.length - 1]?.time ?? new Date(baseTime + 1),
    ]
  );
</script>

<div
  class="h-(--harness-h) w-(--harness-w)"
  style:--harness-w="{width}px"
  style:--harness-h="{height}px"
  data-testid="harness-root"
>
  <Chart
    data={glucoseData}
    x={(d) => d.time}
    y="sgv"
    xScale={scaleTime()}
    {xDomain}
    yDomain={[0, glucoseYMax]}
    padding={{ left: 0, right: 0, top: 0, bottom: 0 }}
  >
    <Svg>
      <GlucoseTrack
        {showAxis}
        {showPoints}
        {areaMode}
        {lineColorMode}
        lineColor={lineColor ?? "var(--glucose-in-range)"}
        {pointColorMode}
        {pointColor}
        areaOpacity={areaOpacity ?? 0.5}
        {visibleOnly}
      />
    </Svg>
  </Chart>
</div>
