<script lang="ts">
  import {
    Spline,
    Area,
    Circle,
    Path,
    Axis,
    LinearGradient,
    ChartClipPath,
    getChartContext,
  } from "layerchart";
  import { bisector, curveMonotoneX } from "d3";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import type { GlucosePoint } from "../view/chart-data-view.svelte.js";
  import { glucoseText, glucoseTickText } from "../format.js";
  import {
    dotScale,
    isDrawn,
    loneRunPoints,
    pointsFit,
    withRunBreaks,
  } from "../view/glucose-runs.js";
  import {
    distinctRangeStops,
    getGlucoseColor,
    getGlucoseColorContinuous,
    glucoseColoring,
    type GlucoseRangePalette,
  } from "../colors.js";
  import {
    areaY0Accessor,
    drawnAreaMode,
    fillStopsFor,
    lineStopsFor,
  } from "../view/glucose-gradient-stops.js";
  import { AreaMode, LineColorMode } from "../enums.js";

  /**
   * GlucoseTrack renders the glucose line/area/points layer of a chart.
   *
   * Customisation is composable across four feature axes:
   *
   * - `lineColorMode` (default `"continuous"`): line strokes along the oklch glucose spectrum unless
   *   overridden to `"threshold"` (one colour per bucket: very-low/low/in-range/high/very-high) or
   *   `"single"` (flat `lineColor`).
   * - `areaMode` (default `"off"`): adds a filled area below the line extending to the chart bottom,
   *   at flat opacity (`"full"`) or fading out toward the bottom (`"baseline"`), or only where the
   *   line deviates outside `[low, high]` (`"deviation"`).
   * - Points (`showPoints` / `pointColorMode` / `pointColor`): mirror the line by default, but can
   *   diverge. Passing `pointColor` alone (without `pointColorMode`) implicitly switches points to
   *   `"single"` mode using that colour.
   * - `areaOpacity` (default 0.5): top of the vertical opacity fade; the fill always fades to
   *   transparent at the chart bottom.
   *
   * While the thresholds are not known all of these give way: the readings draw in one neutral
   * colour, with no deviation area.
   */
  interface Props {
    showAxis?: boolean;
    showPoints?: boolean;
    areaMode?: AreaMode;
    lineColorMode?: LineColorMode;
    lineColor?: string;
    pointColorMode?: LineColorMode;
    pointColor?: string;
    areaOpacity?: number;
    /**
     * The range palette the continuous colours follow; the chart context's when omitted, and the
     * theme's own when that has none.
     */
    rangePalette?: GlucoseRangePalette;
    /**
     * Draw only the readings in the chart's x domain. Two more on each side keep the curve and the
     * points at its edges as the whole series draws them: a monotone curve's segment reads the
     * readings either side of it.
     */
    visibleOnly?: boolean;
    /** Draw the line (or area); off leaves only the points, as Nightscout draws readings. */
    showLine?: boolean;
    /** Point radius in pixels. */
    pointRadius?: number;
    /** Classes for the points. */
    pointClass?: string;
    /**
     * Where the glucose axis sits: "left" in the gutter, or "inside-right" with its labels just
     * inside the plot's right edge, as cgm-remote-monitor draws it.
     */
    axisPlacement?: "left" | "inside-right";
    /** Fixed tick values in mg/dL, in place of the scale's own. */
    axisTicks?: number[];
  }

  let {
    showAxis = true,
    showPoints,
    areaMode = AreaMode.Off,
    lineColorMode = LineColorMode.Continuous,
    lineColor = "var(--glucose-in-range)",
    pointColorMode,
    pointColor,
    areaOpacity = 0.5,
    rangePalette,
    visibleOnly = false,
    showLine = true,
    pointRadius = 3,
    pointClass = "opacity-90",
    axisPlacement = "left",
    axisTicks,
  }: Props = $props();

  /**
   * The radius of an unsmoothed point as a part of a shown one's: half the pixels that each of `count`
   * readings has, so that many stay points and do not close into a band.
   */
  const unsmoothedShare = (count: number, width: number): number =>
    Math.min(0.8, Math.max(0.3, width / Math.max(count, 1) / 2));

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext();

  const glucoseData = $derived(ctx.view.glucoseData);
  const bisectTime = bisector((d: GlucosePoint) => d.time);
  // Numbers, because a mark that is given new data makes the chart build a new x scale: data that
  // depended on the scale itself, and not on the values of its domain, would never settle.
  const domainStart = $derived(Number(chartCtx.xScale.domain()[0]));
  const domainEnd = $derived(Number(chartCtx.xScale.domain()[1]));
  function inWindow(series: GlucosePoint[], marginMs = 0): GlucosePoint[] {
    const first = new Date(domainStart - marginMs);
    const last = new Date(domainEnd + marginMs);
    const start = Math.max(0, bisectTime.left(series, first) - 2);
    return series.slice(start, bisectTime.right(series, last) + 2);
  }
  const inView = (series: GlucosePoint[]) => (visibleOnly ? inWindow(series) : series);
  const drawnData = $derived(inView(glucoseData));
  const drawnInvalid = $derived(inView(ctx.view.invalidGlucoseData));
  const glucoseScale = $derived(ctx.layout.glucose.scale);
  const glucoseAxisScale = $derived(ctx.layout.glucose.axisScale);
  const thresholds = $derived(ctx.view.thresholds);

  const effectiveShowPoints = $derived(showPoints ?? pointsFit(glucoseData.length, chartCtx.width));
  const lineData = $derived(withRunBreaks(drawnData));
  let drawnLoneRuns: GlucosePoint[] = [];
  // A run too short for a line keeps its points wherever points are hidden.
  const loneRuns = $derived.by(() => {
    const dots = dotScale(domainStart, domainEnd, chartCtx.width, pointRadius);
    // Two dot widths past each edge, a run that the slice cuts and that reaches the plot is still
    // longer than a dot is wide.
    const marginMs = 4 * dots.radius * dots.msPerPixel;
    const found = loneRunPoints(inWindow(glucoseData, marginMs), (d) => d.sgv, dots);
    // The same array for the same readings, so a pan does not register the points with the chart
    // again on each frame.
    const unchanged =
      found.length === drawnLoneRuns.length && found.every((d, i) => d === drawnLoneRuns[i]);
    if (!unchanged) drawnLoneRuns = found;
    return drawnLoneRuns;
  });
  const pointData = $derived(effectiveShowPoints ? drawnData : showLine ? loneRuns : []);

  /** One ring for each unsmoothed value, each begun with a move, so that nothing joins them. */
  const unsmoothedRings = $derived.by(() => {
    if (!ctx.legend?.unsmoothed) return "";
    const readings = inWindow(glucoseData);
    const share = unsmoothedShare(readings.length, chartCtx.width);
    const r = Number((pointRadius * share).toFixed(1));
    const half = `a${r},${r} 0 1,0`;
    return readings
      .flatMap(({ time, unsmoothed }) => {
        if (unsmoothed === undefined) return [];
        const left = (chartCtx.xScale(time) - r).toFixed(1);
        const middle = chartCtx.yScale(glucoseScale(unsmoothed)).toFixed(1);
        return `M${left},${middle}${half} ${2 * r},0${half} ${-2 * r},0`;
      })
      .join("");
  });

  const line = $derived(glucoseColoring({ mode: lineColorMode, color: lineColor }, thresholds));
  const points = $derived(
    glucoseColoring(
      {
        mode: pointColorMode ?? (pointColor !== undefined ? LineColorMode.Single : lineColorMode),
        color: pointColor ?? lineColor,
      },
      thresholds
    )
  );

  const area = $derived(drawnAreaMode(areaMode, thresholds));
  const y0 = $derived(area === AreaMode.Off ? undefined : areaY0Accessor(area, thresholds));

  const rangeStops = $derived(
    distinctRangeStops(rangePalette ?? ctx.rangePalette ?? "theme", thresholds)
  );

  const lineStops = $derived(
    lineStopsFor(line.mode, thresholds, glucoseAxisScale, chartCtx.height, rangeStops)
  );

  const fillStops = $derived(fillStopsFor(area, lineStops, line.color, areaOpacity));

  function pointFill(sgv: number): string {
    if (points.mode === LineColorMode.Single) return points.color;
    if (points.mode === LineColorMode.Continuous) return getGlucoseColorContinuous(sgv, rangeStops);
    return getGlucoseColor(sgv, thresholds);
  }

  // A tick on the track's top edge prints level with the swim lane's gutter label.
  const printTicks = $derived.by(() => {
    const [, top] = glucoseAxisScale.domain();
    return glucoseAxisScale.ticks(5).filter((v) => v < top);
  });
</script>

{#if showAxis && axisPlacement === "inside-right"}
  <!-- Whole mmol/L ticks print without their ".0", as Nightscout's do. -->
  <Axis
    placement="right"
    scale={glucoseAxisScale}
    ticks={axisTicks ?? 5}
    format={(v) => glucoseTickText(v, ctx.glucoseUnits, ctx.format.locale)}
    tickLength={-6}
    tickLabelProps={{ class: "fill-foreground", fontSize: 16, textAnchor: "end", dx: -10 }}
  />
{:else if showAxis}
  <Axis
    placement="left"
    scale={glucoseAxisScale}
    ticks={ctx.printing ? printTicks : (axisTicks ?? 5)}
    format={(v) => glucoseText(v, ctx.glucoseUnits, ctx.format.locale)}
    tickLabelProps={{ class: "text-xs fill-muted-foreground" }}
  />
{/if}

{#snippet splineOrArea(stroke: string)}
  {#if area === AreaMode.Off}
    <Spline
      data={lineData}
      x={(d) => d.time}
      defined={isDrawn}
      y={(d) => glucoseScale(d.sgv)}
      {stroke}
      class="stroke-2 fill-none"
      motion="spring"
      curve={curveMonotoneX}
    />
  {:else}
    <LinearGradient
      stops={fillStops}
      units="userSpaceOnUse"
      vertical
      y1="0"
      y2={String(chartCtx.height)}
    >
      {#snippet children({ gradient: fillGrad })}
        <Area
          data={lineData}
          x={(d: GlucosePoint) => d.time}
          defined={isDrawn}
          y1={(d: GlucosePoint) => glucoseScale(d.sgv)}
          {y0}
          line={{ stroke, class: "stroke-2" }}
          fill={fillGrad}
          curve={curveMonotoneX}
        />
      {/snippet}
    </LinearGradient>
  {/if}
{/snippet}

<ChartClipPath>
  {#if unsmoothedRings}
    <!-- Behind the line and hollow, so that a shown value is told from it without color. One mark for
         all of them, for the reason that the points below are one. -->
    <Path
      pathData={unsmoothedRings}
      data-testid="unsmoothed-points"
      class="fill-none stroke-muted-foreground opacity-80 [stroke-width:1] forced-colors:stroke-system-text forced-colors:opacity-100"
    />
  {/if}

  {#if !showLine}
    <!-- Points only. -->
  {:else if line.mode === LineColorMode.Single}
    {@render splineOrArea(line.color)}
  {:else}
    <!-- A percentage extent resolves against the whole SVG, padding included,
         so pin it to the plot area the stops were computed against. -->
    <LinearGradient
      stops={lineStops}
      units="userSpaceOnUse"
      vertical
      y1="0"
      y2={String(chartCtx.height)}
    >
      {#snippet children({ gradient: strokeGrad })}
        {@render splineOrArea(strokeGrad)}
      {/snippet}
    </LinearGradient>
  {/if}

  {#if pointData.length > 0}
    <!-- Single data-mode Circle instead of one <Points> per reading: layerchart
         marks each register with the chart on mount and every registration
         re-runs the chart's mark-dependent deriveds over all marks, so N points
         cost O(N^2) synchronous work. Data mode renders the whole series from
         one mark with a per-point fill accessor. -->
    <Circle
      data={pointData}
      key={(d) => d.time.getTime()}
      cx={(d) => d.time}
      cy={(d) => glucoseScale(d.sgv)}
      r={pointRadius}
      fill={(d) => pointFill(d.sgv)}
      class={pointClass}
    />
  {/if}

  {#if drawnInvalid.length > 0}
    <!-- Off the line, which joins only the readings that count, and outlined, so a reading the
         sensor marked invalid is seen even with points off. -->
    <Circle
      data={drawnInvalid}
      key={(d) => d.time.getTime()}
      cx={(d) => d.time}
      cy={(d) => glucoseScale(d.sgv)}
      r={pointRadius}
      class="fill-muted-foreground stroke-foreground [stroke-width:1]"
    />
  {/if}
</ChartClipPath>
