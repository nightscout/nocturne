<script lang="ts">
  import { page } from "$app/state";
  import {
    basalMayBeHidden,
    noBasalScheduleLabel,
  } from "#lib/components/dashboard/glucose-chart/chart-labels.svelte.js";
  import { Chart, Svg, Axis, Circle, Path, Pattern, Rect, Tooltip } from "layerchart";
  import { scaleTime, scaleLinear } from "d3-scale";
  import { timeScale } from "#lib/components/charts/scale-guards.js";
  import { getActogramData } from "#lib/api/actogram.remote.js";
  import { getBasalSeries } from "#lib/api/generated/chartDatas.generated.remote.js";
  import {
    bgLabel,
    formatInsulinDisplay,
    formatLocale,
    toDate,
    bgText,
  } from "#lib/utils/formatting.js";
  import { basalCountedByBolusText } from "#lib/utils/extended-bolus-text.svelte.js";
  import { shownGlucoseWithUnit } from "#lib/utils/shown-glucose.svelte.js";
  import {
    BasalDeliveryOrigin,
    basalLayers,
    drawnBasal,
    resolveChartColor,
  } from "@nocturne/charts/core";
  import { glucoseAxisMax, paddedAxisMax } from "@nocturne/charts/core";
  import {
    laneForStage,
    HYPNOGRAM_LANE_ORDER,
    laneTexture,
    type SleepLane,
  } from "#lib/utils/sleep-stages.js";
  import { sleepLaneLabel } from "#lib/utils/sleep-stage-labels.svelte.js";
  import { patternClass } from "@nocturne/charts/core";
  import type {
    CountedByBolusDto,
    SleepStageInterval,
    SleepDawnPhenomenon,
  } from "#lib/api/index.js";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  interface Props {
    stages: SleepStageInterval[] | undefined;
    startTime: Date;
    endTime: Date;
    dawnPhenomenon?: SleepDawnPhenomenon | null;
  }

  let { stages, startTime, endTime, dawnPhenomenon }: Props = $props();

  const LANE_HEIGHT = 36;
  const BASAL_LANE_HEIGHT = 28;
  const LABEL_WIDTH = 76;
  const WINDOW_PADDING_MS = 30 * 60 * 1000;
  // Nearest CGM reading counts as "at" the hovered time within this window.
  const GLUCOSE_STALENESS_MS = 15 * 60 * 1000;

  const timeFormatter = $derived(
    new Intl.DateTimeFormat(formatLocale(), { hour: "2-digit", minute: "2-digit" })
  );

  // Chart window: session ±30min so the glucose trace shows lead-in/lead-out context.
  const windowStart = $derived(new Date(startTime.getTime() - WINDOW_PADDING_MS));
  const windowEnd = $derived(new Date(endTime.getTime() + WINDOW_PADDING_MS));

  // Overlay data. Queried directly (not via contextResource) so a failure in
  // either fetch degrades to a stages-only hypnogram instead of tripping the
  // layout-level ResourceGuard for the whole page.
  const actogramQuery = $derived(
    getActogramData({ from: windowStart.getTime(), to: windowEnd.getTime() })
  );
  const basalQuery = $derived(
    getBasalSeries({ startTime: windowStart.getTime(), endTime: windowEnd.getTime() })
  );

  const glucosePoints = $derived(
    actogramQuery.error ? [] : (actogramQuery.current?.glucoseData ?? [])
  );
  const glucoseYMax = $derived(glucoseAxisMax(actogramQuery.current?.glucoseMax));
  const hasGlucose = $derived(glucosePoints.length > 0 && glucoseYMax !== null);

  // The last point holds to here.
  const basalUntil = $derived(new Date(Math.min(windowEnd.getTime(), Date.now())));
  const basalPoints = $derived.by(() => {
    if (basalQuery.error) return [];
    return (basalQuery.current?.points ?? [])
      .filter((p) => p.timestamp != null && p.timestamp < basalUntil.getTime())
      .toSorted((a, b) => (a.timestamp ?? 0) - (b.timestamp ?? 0))
      .map(drawnBasal);
  });
  // A gap beside no rate above 0 still needs a lane to be drawn on.
  const maxBasalRate = $derived.by(() => {
    if (basalQuery.error) return undefined;
    const max = basalQuery.current?.maxBasalRate;
    return max === 0 && basalPoints.some((p) => p.rate == null) ? 1 : max;
  });
  const basalAxisMax = $derived(maxBasalRate === undefined ? null : paddedAxisMax(0, maxBasalRate));
  const hasBasal = $derived(basalPoints.length > 0 && basalAxisMax !== null);

  interface StageSpan {
    start: Date;
    end: Date;
    lane: SleepLane;
  }

  const normalizedStages = $derived.by((): StageSpan[] => {
    const spans: StageSpan[] = [];
    for (const s of stages ?? []) {
      const start = toDate(s.startTime);
      const end = toDate(s.endTime);
      if (!start || !end) continue;
      spans.push({
        start,
        end,
        lane: laneForStage(s.stage ?? "Unknown"),
      });
    }
    return spans;
  });

  const hasStages = $derived(normalizedStages.length > 0);
  const hasUnspecified = $derived(normalizedStages.some((s) => s.lane === "unspecified"));

  // Classic hypnogram order top-to-bottom; Unspecified only added when it occurs.
  const lanes = $derived<SleepLane[]>(
    hasStages
      ? [...HYPNOGRAM_LANE_ORDER, ...(hasUnspecified ? (["unspecified"] as const) : [])]
      : ["unspecified"]
  );

  const laneIndex = $derived(new Map(lanes.map((lane, i) => [lane, i] as const)));

  // Fallback: a single full-width bar in the Unspecified lane when there's no stage data at all.
  const displaySpans = $derived<StageSpan[]>(
    hasStages
      ? normalizedStages
      : [
          {
            start: startTime,
            end: endTime,
            lane: "unspecified",
          },
        ]
  );

  // Vertical layout: stage lanes, then the basal lane (when pump data exists),
  // then the time axis.
  const stagesHeight = $derived(lanes.length * LANE_HEIGHT);
  const basalTop = $derived(stagesHeight + 2);
  const chartHeight = $derived(stagesHeight + (hasBasal ? BASAL_LANE_HEIGHT + 4 : 0));

  // Basal lane mapping + rendering, mirroring the glucose chart's BasalTrack:
  // a scheduled-rate step line under the delivered rate, colored by origin.
  const basalFloor = $derived(basalTop + BASAL_LANE_HEIGHT - 2);
  function basalLaneY(rate: number, max: number): number {
    return basalFloor - Math.min(rate / max, 1) * (BASAL_LANE_HEIGHT - 4);
  }

  // Matches BasalTrack.getBasalOpacity so temp/manual delivery reads stronger
  // than scheduled and suspended reads faint.
  function basalOpacity(origin: BasalDeliveryOrigin | undefined): number {
    switch (origin) {
      case BasalDeliveryOrigin.Algorithm:
        return 0.8;
      case BasalDeliveryOrigin.Manual:
      case BasalDeliveryOrigin.ExtendedBolus:
        return 0.9;
      case BasalDeliveryOrigin.Suspended:
        return 0.5;
      case BasalDeliveryOrigin.Inferred:
        return 0.4;
      default:
        return 0.6;
    }
  }

  /**
   * Step-after path over scheduledRate, held until the next point (last held to basalUntil). A
   * point with no scheduled rate has no schedule covering it, so it breaks the path.
   */
  function buildScheduledPath(xScale: (d: Date) => number, max: number): string {
    let d = "";
    let inRun = false;
    for (let i = 0; i < basalPoints.length; i++) {
      const p = basalPoints[i];
      if (p.scheduledRate == null) {
        inRun = false;
        continue;
      }
      const x1 = xScale(new Date(p.timestamp ?? 0));
      const x2 =
        i < basalPoints.length - 1
          ? xScale(new Date(basalPoints[i + 1].timestamp ?? 0))
          : xScale(basalUntil);
      const y = basalLaneY(p.scheduledRate, max);
      d += `${inRun ? "L" : "M"} ${x1} ${y} L ${x2} ${y} `;
      inRun = true;
    }
    return d.trim();
  }

  const hasScheduledBasal = $derived(basalPoints.some((p) => p.scheduledRate != null));

  // Glucose overlay spans the stage-lane region.
  const glucoseScale = $derived(
    glucoseYMax === null ? null : scaleLinear([0, glucoseYMax], [stagesHeight, 0])
  );
  const glucoseTicks = $derived(
    glucoseScale === null || glucoseYMax === null
      ? []
      : glucoseScale.ticks(3).filter((v) => v > 0 && v < glucoseYMax)
  );

  function buildGlucosePath(xScale: (d: Date) => number, scale: (sgv: number) => number): string {
    return glucosePoints
      .map((p, i) => `${i === 0 ? "M" : "L"} ${xScale(new Date(p.mills))} ${scale(p.sgv)}`)
      .join(" ");
  }

  const dawnWindow = $derived.by(() => {
    if (!dawnPhenomenon) return null;
    const start = toDate(dawnPhenomenon.windowStart);
    const end = toDate(dawnPhenomenon.windowEnd);
    if (!start || !end) return null;
    return { start, end };
  });

  // ---- Tooltip lookups (presentational: nearest reading / containing span) ----

  interface TooltipData {
    time: Date;
    glucose: { text: string; color: string } | null;
    stageLane: SleepLane | null;
    basalRate: number | null;
    /** The time has a basal lane but no known rate. */
    basalUnknown: boolean;
    scheduledBasalRate: number | null;
    extendedBolusRate: number | null;
    countedByBolus: CountedByBolusDto | null;
  }

  function nearestGlucose(at: number): TooltipData["glucose"] {
    let best: (typeof glucosePoints)[number] | null = null;
    let bestDist = Infinity;
    for (const p of glucosePoints) {
      const dist = Math.abs(p.mills - at);
      if (dist < bestDist) {
        best = p;
        bestDist = dist;
      }
    }
    if (!best || bestDist > GLUCOSE_STALENESS_MS) return null;
    return { text: shownGlucoseWithUnit(best.sgv, best.outsideSensorRange), color: best.color };
  }

  function stageAt(at: number): SleepLane | null {
    const span = displaySpans.find((s) => s.start.getTime() <= at && at < s.end.getTime());
    return span ? span.lane : null;
  }

  function basalAt(at: number): {
    rate: number | null;
    unknown: boolean;
    scheduled: number | null;
    extendedBolus: number | null;
    countedByBolus: CountedByBolusDto | null;
  } {
    let countedByBolus: CountedByBolusDto | null = null;
    if (!hasBasal)
      return { rate: null, unknown: false, scheduled: null, extendedBolus: null, countedByBolus };
    let rate: number | null = null;
    let unknown = false;
    let scheduled: number | null = null;
    let extendedBolus: number | null = null;
    for (const p of basalPoints) {
      if ((p.timestamp ?? 0) > at) break;
      rate = p.rate ?? null;
      unknown = rate === null;
      scheduled = p.scheduledRate ?? null;
      extendedBolus = p.extendedBolusRate ?? null;
      countedByBolus = p.countedByBolus ?? null;
    }
    return { rate, unknown, scheduled, extendedBolus, countedByBolus };
  }

  function tooltipDataAt(time: Date): TooltipData {
    const at = time.getTime();
    const basal = basalAt(at);
    return {
      time,
      glucose: nearestGlucose(at),
      stageLane: stageAt(at),
      basalRate: basal.rate,
      basalUnknown: basal.unknown,
      scheduledBasalRate: basal.scheduled,
      extendedBolusRate: basal.extendedBolus,
      countedByBolus: basal.countedByBolus,
    };
  }
</script>

<div class="w-full overflow-x-auto print:overflow-visible">
  <ChartSummary
    text="Sleep stages through the night, with one lane for each stage. Glucose and basal rate show below when the night has them."
  />
  <div class="h-(--chart-h) min-w-[480px]" style:--chart-h="{chartHeight + 28}px">
    <Chart
      data={[]}
      xScale={scaleTime()}
      yScale={scaleLinear()}
      xDomain={[windowStart, windowEnd]}
      yDomain={[0, chartHeight]}
      padding={{ top: 4, right: hasGlucose ? 48 : 8, bottom: 24, left: LABEL_WIDTH }}
    >
      {#snippet children({ context })}
        <Svg>
          <!-- Lane backgrounds + labels -->
          {#each lanes as lane, i (lane)}
            {@const y = i * LANE_HEIGHT}
            <Rect
              x={context.xScale(windowStart)}
              {y}
              width={Math.max(context.xScale(windowEnd) - context.xScale(windowStart), 0)}
              height={LANE_HEIGHT - 2}
              fill="var(--muted)"
              class="opacity-15"
            />
            <text
              x={-LABEL_WIDTH + 8}
              y={y + LANE_HEIGHT / 2 + 4}
              class="text-2xs fill-muted-foreground font-medium"
            >
              {sleepLaneLabel(lane)}
            </text>
          {/each}

          <!-- Dawn window overlay -->
          {#if dawnWindow}
            {@const dx = context.xScale(dawnWindow.start)}
            {@const dw = Math.max(context.xScale(dawnWindow.end) - dx, 0)}
            <Rect
              x={dx}
              y={0}
              width={dw}
              height={stagesHeight}
              fill="var(--chart-4)"
              class="opacity-10 pointer-events-none"
            />
            <text x={dx + 4} y={10} class="text-2xs fill-muted-foreground pointer-events-none">
              pre-wake window
            </text>
          {/if}

          <!-- Stage spans -->
          {#each displaySpans as span, i (i)}
            {@const y = (laneIndex.get(span.lane) ?? 0) * LANE_HEIGHT}
            {@const x1 = context.xScale(span.start)}
            {@const x2 = context.xScale(span.end)}
            <Rect
              x={x1}
              y={y + 2}
              width={Math.max(x2 - x1, 1)}
              height={LANE_HEIGHT - 6}
              data-lane={span.lane}
              rx={2}
              class="fill-lane opacity-70 {patternClass(laneTexture(span.lane))}"
            />
          {/each}

          <!-- Glucose overlay across the stage-lane region -->
          {#if hasGlucose && glucoseScale}
            <Path
              pathData={buildGlucosePath((d) => context.xScale(d), glucoseScale)}
              fill="none"
              class="stroke-muted-foreground/50 pointer-events-none"
              strokeWidth={1.5}
            />
            {#each glucosePoints as point, i (i)}
              <Circle
                cx={context.xScale(new Date(point.mills))}
                cy={glucoseScale(point.sgv)}
                r={2}
                fill={point.color}
                class="opacity-80 pointer-events-none"
              />
            {/each}

            <!-- Right-side glucose axis in display units -->
            {#each glucoseTicks as tick (tick)}
              <text
                x={context.width + 6}
                y={glucoseScale(tick) + 3}
                class="text-2xs fill-muted-foreground tabular-nums"
              >
                {bgText(tick)}
              </text>
            {/each}
            <text x={context.width + 6} y={-2} class="text-2xs fill-muted-foreground">
              {bgLabel()}
            </text>
          {/if}

          <!-- Basal swim lane -->
          {#if hasBasal && basalAxisMax !== null}
            <Rect
              x={context.xScale(windowStart)}
              y={basalTop}
              width={Math.max(context.xScale(windowEnd) - context.xScale(windowStart), 0)}
              height={BASAL_LANE_HEIGHT}
              fill="var(--muted)"
              class="opacity-15"
            />
            <text
              x={-LABEL_WIDTH + 8}
              y={basalTop + BASAL_LANE_HEIGHT / 2 + 4}
              class="text-2xs fill-muted-foreground font-medium"
            >
              Basal
            </text>
            <!-- Delivered rate, step area colored by origin -->
            {#each basalPoints as point, i (i)}
              {@const segStart = new Date(point.timestamp ?? 0)}
              {@const segEnd =
                i < basalPoints.length - 1
                  ? new Date(basalPoints[i + 1].timestamp ?? 0)
                  : basalUntil}
              {#if point.rate == null}
                {@const x1 = context.xScale(segStart)}
                <Pattern
                  size={8}
                  lines={{ rotate: 45, color: "var(--insulin-basal-unknown)", opacity: 0.6 }}
                >
                  {#snippet children({ pattern }: { pattern: string })}
                    <rect
                      data-testid="basal-gap"
                      x={x1}
                      y={basalTop}
                      width={Math.max(context.xScale(segEnd) - x1, 1)}
                      height={BASAL_LANE_HEIGHT}
                      fill={pattern}
                    />
                  {/snippet}
                </Pattern>
              {/if}
              {@const fillColor = resolveChartColor(point.fillColor ?? "insulin-basal")}
              {#each basalLayers({ ...point, fillColor }) as layer (layer.from)}
                {@const x1 = context.xScale(segStart)}
                {@const x2 = context.xScale(segEnd)}
                {@const top = basalLaneY(layer.to, basalAxisMax)}
                <Rect
                  x={x1}
                  y={top}
                  width={Math.max(x2 - x1, 1)}
                  height={basalLaneY(layer.from, basalAxisMax) - top}
                  fill={layer.fillColor}
                  opacity={basalOpacity(point.origin)}
                />
              {/each}
            {/each}

            <!-- Scheduled rate, dashed step line -->
            {#if hasScheduledBasal}
              <Path
                pathData={buildScheduledPath((d) => context.xScale(d), basalAxisMax)}
                fill="none"
                class="stroke-muted-foreground/50 pointer-events-none [stroke-dasharray:3_3]"
                strokeWidth={1}
              />
            {/if}
          {/if}

          <!-- Hourly time axis -->
          <Axis
            placement="bottom"
            rule
            ticks={8}
            format={(d: Date) => timeFormatter.format(d)}
            tickLabelProps={{ class: "text-2xs fill-muted-foreground" }}
          />

          <!-- Interaction overlay for the tooltip (topmost layer) -->
          <Rect
            role="presentation"
            x={0}
            y={0}
            width={context.width}
            height={context.height}
            fill="transparent"
            onpointermove={(e) => {
              const svgRect = e.currentTarget.closest("svg")?.getBoundingClientRect();
              if (!svgRect) return;
              const localX = e.clientX - svgRect.left - LABEL_WIDTH;
              const time = timeScale(context.xScale).invert(localX);
              context.tooltip?.show(e, tooltipDataAt(time) satisfies TooltipData);
            }}
            onpointerleave={() => context.tooltip?.hide()}
          />
        </Svg>

        <Tooltip.Root class="print:hidden rounded-lg border border-border px-2.5 py-1.5 shadow-xl">
          {#snippet children({ data: tooltipData })}
            {@const d: TooltipData | undefined = tooltipData}
            {#if d}
              <div class="space-y-1 text-xs">
                <div class="font-medium tabular-nums">{timeFormatter.format(d.time)}</div>
                {#if d.glucose}
                  <div class="flex items-center gap-1.5">
                    <div
                      class="size-2 rounded-full bg-(--dot) color-key"
                      style:--dot={d.glucose.color}
                    ></div>
                    <span class="text-muted-foreground">Glucose</span>
                    <span class="ml-auto pl-3 font-medium tabular-nums">
                      {d.glucose.text}
                    </span>
                  </div>
                {/if}
                {#if d.stageLane}
                  <div class="flex items-center gap-1.5">
                    <div
                      class="size-2 rounded-full bg-lane color-key"
                      data-lane={d.stageLane}
                    ></div>
                    <span class="text-muted-foreground">Stage</span>
                    <span class="ml-auto pl-3 font-medium">{sleepLaneLabel(d.stageLane)}</span>
                  </div>
                {/if}
                {#if d.extendedBolusRate != null}
                  <div class="flex items-center gap-1.5">
                    <div class="size-2 rounded-full bg-insulin-extended-bolus color-key"></div>
                    <span class="text-muted-foreground">Extended bolus</span>
                    <span class="ml-auto pl-3 font-medium tabular-nums">
                      {d.extendedBolusRate.toFixed(2)} U/h
                    </span>
                  </div>
                {/if}
                {#if d.countedByBolus}
                  <div class="max-w-56 text-muted-foreground">
                    {basalCountedByBolusText(
                      formatInsulinDisplay(d.countedByBolus.insulin ?? 0),
                      timeFormatter.format(new Date(d.countedByBolus.time ?? 0))
                    )}
                  </div>
                {/if}
                {#if d.basalRate != null && d.extendedBolusRate == null}
                  <div class="flex items-center gap-1.5">
                    <div class="size-2 rounded-full bg-insulin-basal color-key"></div>
                    <span class="text-muted-foreground">Basal</span>
                    <span class="ml-auto pl-3 font-medium tabular-nums">
                      {d.basalRate.toFixed(2)} U/h
                    </span>
                  </div>
                {/if}
                {#if d.basalUnknown}
                  <div class="flex items-center gap-1.5">
                    <div class="size-2 rounded-full bg-insulin-basal-unknown color-key"></div>
                    <span class="text-muted-foreground">Basal</span>
                    <span class="ml-auto pl-3 font-medium">
                      {noBasalScheduleLabel(basalMayBeHidden(page.data))}
                    </span>
                  </div>
                {/if}
                {#if d.scheduledBasalRate != null && d.scheduledBasalRate !== d.basalRate}
                  <div class="flex items-center gap-1.5">
                    <div class="size-2 rounded-full border border-muted-foreground/50"></div>
                    <span class="text-muted-foreground">Scheduled</span>
                    <span class="ml-auto pl-3 font-medium tabular-nums">
                      {d.scheduledBasalRate.toFixed(2)} U/h
                    </span>
                  </div>
                {/if}
              </div>
            {/if}
          {/snippet}
        </Tooltip.Root>
      {/snippet}
    </Chart>
  </div>

  {#if !hasStages}
    <p class="mt-2 text-sm text-muted-foreground">No stage data recorded for this session.</p>
  {/if}
</div>
