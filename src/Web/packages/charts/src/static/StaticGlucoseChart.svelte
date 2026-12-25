<!--
  GlucoseChart's static mode: the dashboard chart's glucose line and readings in its colour mode,
  the readings the sensor marked invalid off the line, the target band and range limits, the delivered basal along the top, and the bolus and carb
  markers on the line, painted on a canvas. The other tracks (IOB and COB, pump modes, events,
  trackers, forecasts, heart rate, steps, sleep) are not drawn; the summary names what they hold.
-->
<script lang="ts">
  import { Axis, Canvas, Chart, Circle, Path, Rule, Text } from "layerchart";
  import { dashOf } from "../print/patterns.js";
  import { curveMonotoneX, scaleTime } from "d3";
  import { getGlucoseColor, getGlucoseColorContinuous } from "../colors.js";
  import { glucoseText, formatClockTime, type ChartFormat, type GlucoseUnits } from "../format.js";
  import type { ChartLabels } from "../labels.js";
  import { gradientStroke, paint, staticText, type StaticRender } from "../theme/static-theme.js";
  import type { ChartDataView, GlucosePoint } from "../view/chart-data-view.svelte.js";
  import type { ChartThresholds } from "../thresholds.js";
  import { basalLayers } from "../view/basal-presentation.js";
  import { paddedAxisMax } from "../view/track-layout.js";
  import { lineStopsFor } from "../view/glucose-gradient-stops.js";
  import { LineColorMode } from "../enums.js";
  import StaticFrame, {
    staticPadding,
    type StaticKeyItem,
  } from "../report/static/StaticFrame.svelte";
  import { glucoseLinePath, markerPath } from "../report/static/static-marks.js";
  import { dotScale, loneRunPoints, pointsFit } from "../view/glucose-runs.js";

  interface Props {
    still: StaticRender;
    view: ChartDataView;
    thresholds: ChartThresholds;
    glucoseUnits: GlucoseUnits;
    labels: ChartLabels;
    format: ChartFormat;
    lineColorMode: LineColorMode;
  }

  const DOT_RADIUS = 3;

  let { still, view, thresholds, glucoseUnits, labels, format, lineColorMode }: Props = $props();

  const theme = $derived(still.theme);
  const text = $derived(staticText(theme));
  const glucose = $derived(view.glucoseData);
  const invalid = $derived(view.invalidGlucoseData);
  const basal = $derived(view.basalData);
  const domain = $derived<[Date, Date]>([view.displayDateRange.from, view.displayDateRange.to]);

  const maxRate = $derived(
    view.maxBasalRate === undefined ? null : paddedAxisMax(0, view.maxBasalRate)
  );
  const hasBasal = $derived(basal.length > 0 && maxRate !== null);

  const key = $derived.by((): StaticKeyItem[] => {
    const items: StaticKeyItem[] = [
      {
        label: labels.glucose,
        color:
          lineColorMode === LineColorMode.Single ? paint(theme, "var(--glucose-in-range)") : null,
        shape: "line",
      },
    ];
    if (hasBasal)
      items.push({
        label: labels.basal,
        color: paint(
          theme,
          basal.find((p) => p.rate != null && p.extendedBolusRate == null)?.fillColor ??
            "var(--insulin-basal)"
        ),
      });
    if (hasBasal && basal.some((p) => p.extendedBolusRate != null))
      items.push({
        label: labels.extendedBolus,
        color: paint(theme, "var(--insulin-extended-bolus)"),
      });
    if (view.basalGaps.length > 0)
      items.push({
        label: labels.noBasalSchedule,
        color: paint(theme, "var(--insulin-basal-unknown)"),
      });
    if (view.bolusMarkers.length > 0)
      items.push({ label: labels.bolus, color: paint(theme, "var(--insulin-bolus)") });
    if (view.carbMarkers.length > 0)
      items.push({ label: labels.carbs, color: paint(theme, "var(--carbs)") });
    if (invalid.length > 0)
      items.push({ label: labels.sensorError, color: paint(theme, "var(--muted-foreground)") });
    return items;
  });
  const padding = $derived(staticPadding({ key: true }));
  const innerHeight = $derived(still.height - padding.top - padding.bottom);
  /** The basal lane's share of the plot, above the glucose. */
  const lane = $derived(hasBasal ? Math.round(innerHeight * 0.16) : 0);
  const yMax = $derived(view.glucoseAxisMaxOver(view.displayDateRange));

  function pointFill(sgv: number): string {
    if (lineColorMode === LineColorMode.Single) return paint(theme, "var(--glucose-in-range)");
    return paint(
      theme,
      lineColorMode === LineColorMode.Continuous
        ? getGlucoseColorContinuous(sgv)
        : getGlucoseColor(sgv, thresholds)
    );
  }

  function lineStroke(yScale: (mgdl: number) => number, height: number): string {
    const stops = lineStopsFor(lineColorMode, thresholds, yScale, height);
    if (!stops) return paint(theme, "var(--glucose-in-range)");
    const gradient = still.gradient?.(
      0,
      height,
      stops.map(([offset, color]): [number, string] => [offset, paint(theme, color)])
    );
    return gradient ? gradientStroke(gradient) : paint(theme, "var(--glucose-in-range)");
  }

  /**
   * The delivered basal as steps hanging from the top of its lane, each rate held to the next point
   * or the end of the series.
   */
  function basalSteps(xScale: (d: Date) => number): { path: string; fill: string }[] {
    const steps: { path: string; fill: string }[] = [];
    if (maxRate === null) return steps;
    for (const [i, point] of basal.entries()) {
      const until = basal[i + 1]?.timestamp ?? view.basalUntil;
      const x0 = xScale(new Date(point.timestamp ?? 0));
      const x1 = xScale(new Date(until));
      for (const { from, to, fillColor } of basalLayers(point)) {
        const top = Math.min(from / maxRate, 1) * (lane - 4);
        const bottom = Math.min(to / maxRate, 1) * (lane - 4);
        steps.push({
          path: `M${x0},${top} L${x1},${top} L${x1},${bottom} L${x0},${bottom} Z`,
          fill: paint(theme, fillColor),
        });
      }
    }
    return steps;
  }

  /** The time with no known rate, hatched over the depth of the lane. */
  function gapHatches(xScale: (d: Date) => number): string {
    const depth = lane - 4;
    return view.basalGaps
      .map(({ start, end }) => {
        const x0 = xScale(start);
        const x1 = xScale(end);
        let path = `M${x0},0 L${x1},0 L${x1},${depth} L${x0},${depth} Z`;
        for (let x = x0 - depth + 6; x < x1; x += 6) {
          const from = Math.max(x, x0);
          const to = Math.min(x + depth, x1);
          if (to > from) path += ` M${from},${from - x} L${to},${to - x}`;
        }
        return path;
      })
      .join(" ");
  }

  /**
   * Each bolus and carb entry at the reading nearest it, a carb raised above a bolus at the same
   * time.
   */
  function markers(xScale: (d: Date) => number, yScale: (v: number) => number) {
    const nearest = (time: Date): GlucosePoint | undefined => {
      let best: GlucosePoint | undefined;
      for (const g of glucose)
        if (
          !best ||
          Math.abs(g.time.getTime() - time.getTime()) <
            Math.abs(best.time.getTime() - time.getTime())
        )
          best = g;
      return best;
    };
    const at = (time: Date) => yScale(nearest(time)?.sgv ?? thresholds.low);
    return [
      ...view.bolusMarkers.map((m, i) => ({
        key: `b${i}`,
        kind: "bolus" as const,
        x: xScale(m.time),
        y: at(m.time),
        automatic: m.bolusType === "AutomaticBolus" || m.bolusType === "Smb",
        text: labels.insulinAmount((m.insulin ?? 0).toFixed(1)),
      })),
      ...view.carbMarkers.map((m, i) => ({
        key: `c${i}`,
        kind: "carbs" as const,
        x: xScale(m.time),
        y: at(m.time) - 34,
        automatic: false,
        text: labels.carbAmount(String(m.carbs ?? 0)),
      })),
    ];
  }
</script>

<Chart
  ssr
  width={still.width}
  height={still.height}
  data={glucose}
  x={(d: GlucosePoint) => d.time}
  xScale={scaleTime()}
  xDomain={domain}
  y={(d: GlucosePoint) => d.sgv}
  yDomain={[0, yMax]}
  yRange={[innerHeight, lane + 6]}
  {padding}
>
  {#snippet children({ context: chart })}
    <Canvas ssrCapture={still.capture}>
      <StaticFrame {theme} title={still.title ?? labels.glucose} context={still.context} {key} />
      <Axis
        placement="left"
        ticks={5}
        grid={{ stroke: text.border }}
        rule={false}
        format={(v: number) => glucoseText(v, glucoseUnits, format.locale)}
        tickLabelProps={{ fill: text.muted, fontSize: 12, style: text.font }}
      />
      <Axis
        placement="bottom"
        format={(v: unknown) => (v instanceof Date ? formatClockTime(v, format) : String(v))}
        rule={{ stroke: text.border }}
        tickLabelProps={{ fill: text.muted, fontSize: 12, style: text.font }}
      />
      <Rule
        y={thresholds.high}
        stroke={paint(theme, "var(--glucose-high)", undefined, 0.5)}
        dashArray={dashOf("target-range-limit")}
      />
      <Rule
        y={thresholds.low}
        stroke={paint(theme, "var(--glucose-low)", undefined, 0.5)}
        dashArray={dashOf("target-range-limit")}
      />
      {#each [...new Set([thresholds.targetLow, thresholds.targetHigh])] as target (target)}
        {#if target != null}
          <Rule
            y={target}
            stroke={paint(theme, "var(--glucose-in-range)", undefined, 0.7)}
            dashArray={dashOf("glucose-target")}
          />
        {/if}
      {/each}
      {#each basalSteps(chart.xScale) as step, i (i)}
        <Path pathData={step.path} fill={step.fill} stroke="none" />
      {/each}
      {#if view.basalGaps.length > 0 && lane > 0}
        <Path
          pathData={gapHatches(chart.xScale)}
          stroke={paint(theme, "var(--insulin-basal-unknown)")}
          strokeWidth={1}
          fill="none"
        />
      {/if}
      {#if lane > 0}
        <Text x={4} y={14} value={labels.basal} fill={text.muted} fontSize={11} style={text.font} />
      {/if}
      <Path
        pathData={glucoseLinePath(
          glucose,
          (d) => chart.xScale(d.time),
          chart.yScale,
          curveMonotoneX
        )}
        stroke={lineStroke(chart.yScale, chart.height)}
        strokeWidth={2}
        fill="none"
      />
      {@const points = pointsFit(glucose.length, chart.width)
        ? glucose
        : loneRunPoints(
            glucose,
            (d) => d.sgv,
            dotScale(domain[0], domain[1], chart.width, DOT_RADIUS)
          )}
      {#if points.length > 0}
        <Circle
          data={points}
          cx={(d: GlucosePoint) => d.time}
          cy={(d: GlucosePoint) => d.sgv}
          r={DOT_RADIUS}
          fill={(d: GlucosePoint) => pointFill(d.sgv)}
        />
      {/if}
      {#if invalid.length > 0}
        <Circle
          data={invalid}
          cx={(d: GlucosePoint) => d.time}
          cy={(d: GlucosePoint) => d.sgv}
          r={DOT_RADIUS}
          fill={paint(theme, "var(--muted-foreground)")}
          stroke={paint(theme, "var(--foreground)")}
          strokeWidth={1}
        />
      {/if}
      {#each markers(chart.xScale, chart.yScale) as marker (marker.key)}
        {@const color = paint(
          theme,
          marker.kind === "bolus" ? "var(--insulin-bolus)" : "var(--carbs)"
        )}
        <Path
          pathData={markerPath(marker.kind, marker.x, marker.y)}
          fill={marker.automatic ? "none" : color}
          stroke={marker.automatic ? color : "none"}
          strokeWidth={1.5}
          opacity={0.9}
        />
        <Text
          x={marker.x}
          y={marker.kind === "bolus" ? marker.y + 20 : marker.y - 11}
          value={marker.text}
          textAnchor="middle"
          fill={color}
          fontSize={10}
          style={text.strong}
        />
      {/each}
    </Canvas>
  {/snippet}
</Chart>
