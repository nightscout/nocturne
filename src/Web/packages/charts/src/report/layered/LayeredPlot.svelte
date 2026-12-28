<!--
  A chart panel's tracks inside one layerchart chart: each track's band of the plot, its left and
  right value axes, the glucose limits on a glucose side, and each drawn layer as its mark. Each run
  of tracks along one axis (axisGroups) draws over its own horizontal scale and bottom axis; the first
  run's is the chart's own. It draws into whatever layer it sits in, the page's Svg or an image's
  Canvas, from the same geometry (layered-layout.ts); `paint` turns a colour expression into what
  that layer paints with. On the page it gives the point under the pointer (`focus`): the run of
  tracks it is over and that run's slot there, which the crosshair spans; `step` moves it from the
  keyboard.
-->
<script lang="ts">
  import { Axis, Circle, getChartContext, Group, Line, Rect, Text } from "layerchart";
  import { scaleLinear, scaleTime } from "d3-scale";
  import { untrack } from "svelte";
  import type { ChartFormat } from "../../format.js";
  import type { ChartLabels } from "../../labels.js";
  import type { TextureKey } from "../../print/patterns.js";
  import type { GradientStop } from "../../view/glucose-gradient-stops.js";
  import type { LineColorMode } from "../../enums.js";
  import { reportGlucoseStops } from "../glucose-scale.js";
  import {
    formatReportValueWithUnit,
    type ReportLayer,
    type ReportPanel,
    type ReportXKind,
  } from "../types.js";
  import {
    axisGroups,
    closedDay,
    drawnLayers,
    fromDomain,
    groupAt,
    groupSpan,
    isTimeAxis,
    lineEnds,
    nearestSlot,
    paintOrder,
    slots,
    sideScales,
    stepValueAt,
    toDomain,
    trackBands,
    WORD_PIXELS,
    xExtent,
    xFieldOf,
    type ChartHorizon,
    type PlotFocus,
    type SharedSides,
    type SideScale,
    type TrackBand,
  } from "./layered-layout.js";
  import { axisTimeTicks } from "./axis-format.js";
  import MarkArea from "../marks/MarkArea.svelte";
  import MarkBand from "../marks/MarkBand.svelte";
  import MarkBars from "../marks/MarkBars.svelte";
  import MarkLine from "../marks/MarkLine.svelte";
  import MarkMarkers from "../marks/MarkMarkers.svelte";
  import MarkPoints from "../marks/MarkPoints.svelte";
  import MarkSpans from "../marks/MarkSpans.svelte";
  import MarkSteps from "../marks/MarkSteps.svelte";
  import type { MarkText } from "../marks/mark-text.js";

  interface Props {
    panel: ReportPanel;
    labels?: ChartLabels;
    lineColorMode: Exclude<LineColorMode, typeof LineColorMode.Single>;
    /**
     * The colour a mark paints with for a colour expression: the expression itself on the page, a
     * theme colour on a canvas.
     */
    paint: (css: string) => string;
    /**
     * A canvas's gradient stroke for a line coloured by glucose; none on the page, which draws an
     * SVG gradient.
     */
    gradient?: (stops: GradientStop[], height: number) => string | undefined;
    tickLabels: Record<string, unknown>;
    text: MarkText;
    format: ChartFormat;
    /** A tick's words on an axis along `kind`. */
    formatTick: (value: unknown, kind: ReportXKind) => string;
    /** Draw a rule at the slot under the pointer, on the page. */
    hover?: boolean;
    /** Hears the run of tracks and its slot under the pointer, or null, as it changes. */
    onfocus?: (focus: PlotFocus | null) => void;
    /**
     * Values each track's sides cover beyond their own, by track id, so small multiples share one
     * scale.
     */
    valueExtents?: Record<string, SharedSides>;
    /**
     * The paint of a texture's ink laid over a mark's own fill; none where the layer cannot draw
     * one (a canvas).
     */
    texture?: (key: TextureKey) => string | undefined;
    /** Time after the data that the axis shows: `now` is marked and the time after it shaded. */
    horizon?: ChartHorizon;
    /** The host's words around the date a step was reached; the date alone without them. */
    reachedText?: (date: string) => string;
  }

  let {
    panel,
    labels,
    lineColorMode,
    paint,
    gradient,
    tickLabels,
    text,
    format,
    formatTick,
    hover = false,
    valueExtents,
    texture,
    onfocus,
    horizon,
    reachedText,
  }: Props = $props();

  const chart = getChartContext();
  const groups = $derived(axisGroups(panel));
  const bands = $derived(
    trackBands(
      panel.tracks,
      chart.height,
      undefined,
      panel.tracks.map((_, i) => groups.some((g) => g.first === i))
    )
  );
  const high = $derived(panel.thresholds?.high ?? null);
  const scales = $derived(
    panel.tracks.map((track, i) => sideScales(track, bands[i], high, valueExtents?.[track.id]))
  );

  /** A horizontal scale: the chart's own, or a time or linear one over a later group. */
  interface XScale {
    (value: Date | number): unknown;
    invert?: (px: number) => unknown;
  }

  /** Each group's horizontal scale over the plot's width: the chart's own for the first. */
  const xScales = $derived(
    groups.map((group, g): XScale => {
      if (g === 0) return chart.xScale;
      const [from, to] = xExtent(group.panel);
      return isTimeAxis(group.kind)
        ? scaleTime()
            .domain([
              new Date(Number(toDomain(group.kind, from))),
              new Date(Number(toDomain(group.kind, to))),
            ])
            .range([0, chart.width])
        : scaleLinear().domain([from, to]).range([0, chart.width]);
    })
  );
  /** Each track's group, by track index. */
  const groupOf = $derived(panel.tracks.map((_, i) => groups.findLastIndex((g) => g.first <= i)));
  const xOf = (t: number) => {
    const g = groupOf[t];
    const kind = groups[g].kind;
    const scale = xScales[g];
    return (raw: number) => Number(scale(toDomain(kind, raw)));
  };

  /** Each group's slots, the x values the pointer and the keyboard move between. */
  const groupSlots = $derived(groups.map((group) => slots(group.panel)));
  const pixelOf = (g: number, raw: number) => Number(xScales[g](toDomain(groups[g].kind, raw)));
  /**
   * The slot of group `g` nearest the pixel `px` along `scale`, or null where the scale cannot
   * invert.
   */
  function slotAt(g: number, scale: XScale, px: number): number | null {
    const value = scale.invert?.(px);
    if (!(value instanceof Date) && typeof value !== "number") return null;
    return nearestSlot(groupSlots[g], fromDomain(groups[g].kind, value));
  }
  /** The raw x a tooltip's datum carries, or null. */
  function rawOf(data: unknown): number | null {
    return typeof data === "object" &&
      data !== null &&
      "raw" in data &&
      typeof data.raw === "number"
      ? data.raw
      : null;
  }

  /**
   * The run the pointer is over and its slot there: the first run's from the tooltip's data,
   * another's from the pointer.
   */
  const pointed = $derived.by((): PlotFocus | null => {
    const data: unknown = chart.tooltip.data;
    if (!hover || !data || groups.length === 0) return null;
    const g = groupAt(groups, bands, chart.tooltip.y - chart.padding.top);
    const raw = g === 0 ? rawOf(data) : slotAt(g, xScales[g], chart.tooltip.x - chart.padding.left);
    return raw === null ? null : { group: g, raw, x: pixelOf(g, raw) };
  });
  $effect(() => {
    const focus = pointed;
    untrack(() => onfocus?.(focus));
  });
  $effect(() => () => untrack(() => onfocus?.(null)));

  /**
   * Moves the focus one slot along its run (`along`, -1 or 1), or to the next run up or down
   * (`across`), and shows the tooltip there, as the pointer would.
   */
  export function step(along: number, across = 0) {
    const from = pointed ?? { group: 0, raw: groupSlots[0]?.[0] ?? 0, x: 0 };
    const g = Math.min(groups.length - 1, Math.max(0, from.group + across));
    const xs = groupSlots[g];
    if (xs.length === 0) return;
    const at =
      g === from.group ? xs.indexOf(from.raw) : xs.indexOf(nearestSlot(xs, from.raw) ?? xs[0]);
    const next =
      pointed === null ? 0 : Math.min(xs.length - 1, Math.max(0, (at < 0 ? 0 : at) + along));
    const raw = xs[next];
    const span = groupSpan(groups, bands, g);
    const firstRaw = g === 0 ? raw : (slotAt(0, xScales[0], pixelOf(g, raw)) ?? raw);
    chart.tooltip.show({
      data: { raw: firstRaw, x: toDomain(groups[0].kind, firstRaw) },
      point: {
        x: pixelOf(g, raw) + chart.padding.left,
        y: (span.top + span.bottom) / 2 + chart.padding.top,
      },
    });
  }

  /** Takes the tooltip away, as the pointer leaving the plot does. */
  export function clear() {
    chart.tooltip.hide();
  }

  /**
   * Where each group's bottom axis sits: under its last track, the last group's at the chart's
   * foot.
   */
  function axisY(g: number): number {
    if (g === groups.length - 1) return chart.height;
    const last = groups[g + 1].first - 1;
    return bands[last].bottom + AXIS_GAP;
  }
  const AXIS_GAP = 4;

  /**
   * The axis a scatter, a lag or minutes from an event lies along, named beside it where the panel
   * has more than one axis.
   */
  function caption(g: number): string | null {
    if (
      groups.length < 2 ||
      (groups[g].kind !== "value" && groups[g].kind !== "lag" && groups[g].kind !== "offset")
    )
      return null;
    const first = groups[g].panel.tracks.flatMap((t) => drawnLayers(t))[0];
    const field = first?.fields.find((f) => f.name === xFieldOf(first));
    return field ? `${field.label}${field.unit ? ` (${field.unit})` : ""}` : null;
  }

  function sideOf(t: number, layer: ReportLayer): SideScale | null {
    return layer.side === "right" ? scales[t].right : scales[t].left;
  }

  /** Stops that colour a glucose line on its side's scale, over the whole plot's height. */
  function glucoseStops(side: SideScale | null): GradientStop[] | null {
    if (!side || !panel.thresholds) return null;
    return reportGlucoseStops(panel.thresholds, lineColorMode, side.toPixel, chart.height);
  }

  const axisScale = (side: SideScale, band: TrackBand) =>
    scaleLinear().domain(side.domain).range([band.bottom, band.top]);

  /**
   * A side that plots only glucose is marked at the glucose limits it spans, as the AGP marks its
   * axis. Any other side is marked at a few even steps, so a value plotted beside glucose in the
   * same unit, such as a change, keeps labels.
   */
  function axisTicks(
    t: number,
    right: boolean,
    side: SideScale,
    band: TrackBand
  ): number | number[] {
    if (panel.thresholds && plotsOnlyGlucose(t, right)) {
      const { veryLow, low, high, veryHigh } = panel.thresholds;
      return [veryLow, low, high, veryHigh].filter(
        (limit) => limit >= side.domain[0] && limit <= side.domain[1]
      );
    }
    return band.height < 80 ? 2 : 4;
  }

  function plotsOnlyGlucose(t: number, right: boolean): boolean {
    const plotted = drawnLayers(panel.tracks[t])
      .filter((l) => l.side === (right ? "right" : "left"))
      .flatMap((l) => (l.bindings.y ?? []).map((name) => l.fields.find((f) => f.name === name)));
    return plotted.length > 0 && plotted.every((f) => f?.glucoseScale);
  }

  /** Whether a side of a track holds a glucose field, so the glucose limits are drawn across it. */
  function glucoseSide(t: number, right: boolean): boolean {
    return drawnLayers(panel.tracks[t]).some(
      (l) => (l.side === "right") === right && l.fields.some((f) => f.glucoseScale)
    );
  }

  /**
   * Where the horizon's `now` is on the first run's axis, when that run is along time and `now` is
   * inside the plot.
   */
  const nowX = $derived.by(() => {
    if (!horizon || groups.length === 0 || groups[0].kind !== "time") return null;
    const px = pixelOf(0, horizon.now);
    return Number.isFinite(px) && px >= 0 && px < chart.width ? px : null;
  });

  /**
   * The pixels the words of `now` take each side of its rule, which the named time's words keep
   * clear of.
   */
  const NOW_WORDS = 28;

  /**
   * The horizon's named time: where its rule is, or no rule for a time after the axis ends, and
   * where its words are. Null when the plot has no horizon, or the time is before the axis starts.
   */
  const named = $derived.by(() => {
    if (!horizon?.mark || nowX === null) return null;
    const px = pixelOf(0, horizon.mark.at);
    if (!Number.isFinite(px) || px < 0) return null;
    if (px > chart.width) return { rule: null, x: chart.width, anchor: "end" as const };
    if (chart.width - px < 48) return { rule: px, x: chart.width, anchor: "end" as const };
    if (px < nowX) {
      // Words that end at the rule would start before the plot does where the rule is near its left edge.
      const x = Math.min(px, nowX - NOW_WORDS);
      return x < horizon.mark.label.length * WORD_PIXELS
        ? { rule: px, x: px + 4, anchor: "start" as const }
        : { rule: px, x, anchor: "end" as const };
    }
    return {
      rule: px,
      x: Math.max(px, nowX + NOW_WORDS),
      anchor: px - nowX < NOW_WORDS * 2 ? ("start" as const) : ("middle" as const),
    };
  });

  /** The horizon's pin: where the step in force meets the named time, when its rule is drawn. */
  const pin = $derived.by(() => {
    const given = horizon?.mark?.pin;
    if (!horizon?.mark || !given || !named || named.rule === null) return null;
    for (const t of panel.tracks.keys()) {
      const layer = drawnLayers(panel.tracks[t]).find((l) => l.id === given.layer);
      const side = layer && groupOf[t] === 0 ? sideOf(t, layer) : null;
      const value = layer && side ? stepValueAt(layer, horizon.mark.at) : null;
      if (side && value !== null)
        return { x: named.rule, y: side.toPixel(value), head: given.head };
    }
    return null;
  });

  /**
   * The end of each measured line at the horizon's `now`, with its value. The words are beside the
   * mark, in the time after now, on the side of the line that the step in force is not; before now
   * where that time is too short for them.
   */
  const ends = $derived.by(() => {
    if (!horizon || nowX === null) return [];
    const now = horizon.now;
    const x = nowX;
    return panel.tracks.flatMap((track, t) => {
      if (groupOf[t] !== 0) return [];
      const layers = drawnLayers(track);
      return layers.flatMap((layer) => {
        const side = sideOf(t, layer);
        if (!side) return [];
        const step = layers
          .filter((l) => l.mark === "steps" && l.side === layer.side)
          .map((l) => stepValueAt(l, now))
          .find((value) => value !== null);
        return lineEnds(layer, now).map(({ field, value, word, color }) => {
          const words = word ?? formatReportValueWithUnit(value, field, format);
          const fits =
            x + END_GAP + words.length * WORD_PIXELS <= chart.width + chart.padding.right;
          const under = step != null && value < step;
          const y = side.toPixel(value);
          return {
            key: `${layer.id}-${field.name}`,
            x,
            y,
            color,
            words,
            wordsX: fits ? x + END_GAP : x - END_GAP,
            wordsY: under ? Math.min(y + 14, chart.height - 2) : y - 6,
            anchor: fits ? ("start" as const) : ("end" as const),
          };
        });
      });
    });
  });
  const END_GAP = 7;

  const LIMITS = [
    "color-mix(in srgb, var(--glucose-low) 60%, var(--background))",
    "color-mix(in srgb, var(--glucose-high) 60%, var(--background))",
  ];
</script>

{#if horizon && nowX !== null}
  <Rect
    x={nowX}
    y={0}
    width={chart.width - nowX}
    height={chart.height}
    class="fill-muted/70"
    data-testid="report-horizon"
  />
{/if}
{#each panel.tracks as track, t (track.id)}
  {@const band = bands[t]}
  {@const sides = scales[t]}
  {@const x = xOf(t)}
  {#if track.title && !track.layers.every((l) => l.mark === "spans")}
    <Text
      x={6}
      y={t === 0 ? band.top + 12 : band.top - 5}
      value={track.title}
      fontSize={11}
      {...text.muted}
    />
  {/if}
  {#if sides.left}
    <Axis
      placement="left"
      scale={axisScale(sides.left, band)}
      ticks={axisTicks(t, false, sides.left, band)}
      tickOcclusion
      rule={false}
      tickLabelProps={tickLabels}
    />
  {/if}
  {#if sides.right}
    <Axis
      placement="right"
      scale={axisScale(sides.right, band)}
      ticks={axisTicks(t, true, sides.right, band)}
      tickOcclusion
      rule={false}
      tickLabelProps={tickLabels}
    />
  {/if}
  {#if panel.thresholds}
    {#each [sides.left, sides.right] as side, s (s)}
      {#if side && glucoseSide(t, s === 1)}
        {#each [panel.thresholds.low, panel.thresholds.high] as limit, k (k)}
          {#if limit >= side.domain[0] && limit <= side.domain[1]}
            <Line
              x1={0}
              x2={chart.width}
              y1={side.toPixel(limit)}
              y2={side.toPixel(limit)}
              stroke={paint(LIMITS[k])}
              strokeWidth={1}
              dashArray="4 4"
            />
          {/if}
        {/each}
      {/if}
    {/each}
  {/if}
  {#each paintOrder(track) as layer (layer.id)}
    {@const side = sideOf(t, layer)}
    {#if layer.mark === "spans"}
      <MarkSpans {layer} {band} {x} {paint} {text} laneX={-chart.padding.left + 6} />
    {:else if layer.mark === "markers"}
      <MarkMarkers
        {layer}
        {track}
        {band}
        {x}
        yOf={(l) => sideOf(t, l)?.toPixel ?? null}
        {paint}
        {labels}
        {text}
        {format}
      />
    {:else if side}
      {#if layer.mark === "line"}
        <MarkLine
          layer={closedDay(layer)}
          {x}
          y={side.toPixel}
          {paint}
          glucoseStops={glucoseStops(side)}
          {gradient}
          plotHeight={chart.height}
        />
      {:else if layer.mark === "area"}
        <MarkArea layer={closedDay(layer)} {x} y={side.toPixel} {paint} {texture} />
      {:else if layer.mark === "band"}
        <MarkBand
          layer={closedDay(layer)}
          {x}
          y={side.toPixel}
          {paint}
          glucoseStops={glucoseStops(side)}
          {gradient}
          plotHeight={chart.height}
          {texture}
        />
      {:else if layer.mark === "bars"}
        <MarkBars
          {layer}
          {x}
          y={side.toPixel}
          {paint}
          plotWidth={chart.width}
          {texture}
          behind={drawnLayers(track).some(
            (l) => l.mark === "line" || l.mark === "points" || l.mark === "band"
          )}
        />
      {:else if layer.mark === "points"}
        <MarkPoints {layer} {x} y={side.toPixel} {paint} />
      {:else if layer.mark === "steps"}
        <MarkSteps
          {layer}
          {x}
          y={side.toPixel}
          {paint}
          {text}
          formatDate={(at) => formatTick(at, "day")}
          {reachedText}
          limit={nowX !== null && groupOf[t] === 0 ? nowX - 4 : chart.width + chart.padding.right}
        />
      {/if}
    {/if}
  {/each}
{/each}
{#if groups.length === 1}
  <Axis
    placement="bottom"
    ticks={axisTimeTicks(groups[0].kind, format)}
    format={(value) => formatTick(value, groups[0].kind)}
    tickOcclusion
    rule={false}
    tickLabelProps={tickLabels}
  />
{:else}
  {#each groups as group, g (group.first)}
    {@const words = caption(g)}
    <Group y={axisY(g) - chart.height}>
      <Axis
        placement="bottom"
        scale={xScales[g]}
        ticks={axisTimeTicks(group.kind, format)}
        format={(value) => formatTick(value, group.kind)}
        tickOcclusion
        rule={false}
        tickLabelProps={tickLabels}
      />
    </Group>
    {#if words}
      <Text
        x={chart.width}
        y={axisY(g) - 4}
        value={words}
        textAnchor="end"
        fontSize={11}
        {...text.muted}
      />
    {/if}
  {/each}
{/if}
{#if horizon && nowX !== null}
  <Line
    x1={nowX}
    x2={nowX}
    y1={0}
    y2={chart.height}
    class="stroke-muted-foreground"
    data-testid="report-horizon-now"
  />
  <Text
    x={nowX}
    y={-8}
    value={horizon.nowLabel}
    textAnchor="middle"
    fontSize={11}
    {...text.muted}
    data-testid="report-horizon-now-label"
  />
  {#if horizon.mark && named}
    {#if named.rule !== null}
      <Line
        x1={named.rule}
        x2={named.rule}
        y1={0}
        y2={chart.height}
        class="stroke-muted-foreground"
        dashArray="2 3"
        data-testid="report-horizon-mark"
      />
    {/if}
    <Text
      x={named.x}
      y={-8}
      value={horizon.mark.label}
      textAnchor={named.anchor}
      fontSize={11}
      {...text.strong}
      data-testid="report-horizon-mark-label"
    />
  {/if}
  {#each ends as end (end.key)}
    <Circle
      cx={end.x}
      cy={end.y}
      r={3.5}
      fill={paint(end.color)}
      stroke={paint("var(--background)")}
      strokeWidth={1.5}
      data-testid="report-line-end"
    />
    <Text
      x={end.wordsX}
      y={end.wordsY}
      value={end.words}
      textAnchor={end.anchor}
      fontSize={11}
      {...text.strong}
      data-testid="report-line-end-value"
    />
  {/each}
  {#if pin}
    <Circle
      cx={pin.x}
      cy={pin.y}
      r={5}
      fill={paint(pin.head === "filled" ? "var(--foreground)" : "var(--background)")}
      stroke={paint("var(--foreground)")}
      strokeWidth={2}
      dashArray={pin.head === "dashed" ? "2.5 2" : undefined}
      data-testid="report-horizon-pin"
      data-head={pin.head}
    />
  {/if}
{/if}
{#if hover && pointed}
  {@const span = groupSpan(groups, bands, pointed.group)}
  <Line
    x1={pointed.x}
    x2={pointed.x}
    y1={span.top}
    y2={span.bottom}
    class="stroke-muted-foreground/50"
    data-testid="report-crosshair"
  />
{/if}
