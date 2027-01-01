<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  /**
   * Stacked sleep-stage composition chart for the trends page: one bar per calendar day across the
   * full selected range (gaps for days with no recorded night), plus a compact stage-composition
   * reference panel.
   */
  import {
    formatShortDate,
    formatWeekdayLabel,
    wholePercent,
    wholePercentRange,
  } from "#lib/utils/formatting.js";
  import { Chart, Svg, Axis, Rect, Tooltip } from "layerchart";
  import { scaleBand, scaleLinear } from "d3-scale";
  import { bandScale } from "#lib/components/charts/scale-guards.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { SLEEP_COMPOSITION_SEGMENTS, laneTexture } from "#lib/utils/sleep-stages.js";
  import { sleepLaneLabel } from "#lib/utils/sleep-stage-labels.svelte.js";
  import { patternClass } from "@nocturne/charts/core";
  import ChartKey from "#lib/components/charts/print/ChartKey.svelte";
  import { localDayStart } from "#lib/utils/timezone.js";
  import { indexBy } from "#lib/utils/collections.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import {
    SleepScoreSource,
    type SleepNightSummary,
    type SleepStageReferenceRangeSet,
  } from "#lib/api/index.js";

  interface Props {
    /** Nights already filtered to the selected date range / source. */
    nights: SleepNightSummary[];
    /** Every `YYYY-MM-DD` day the report covers, as the API served it, including gaps. */
    days: string[];
    meanDeepPct?: number | undefined;
    meanRemPct?: number | undefined;
    referenceRanges?: SleepStageReferenceRangeSet | undefined;
    /** deepMinutesDelta from summary.last7dVsPrior7d, when available. */
    deepMinutesDelta?: number | undefined;
  }

  let { nights, days, meanDeepPct, meanRemPct, referenceRanges, deepMinutesDelta }: Props =
    $props();

  type SegmentKey = (typeof SLEEP_COMPOSITION_SEGMENTS)[number]["key"];

  interface DaySegment {
    key: SegmentKey;
    label: string;
    lane: string;
    minutes: number;
    y0: number;
    y1: number;
  }

  interface DayRow {
    dayKey: string;
    date: Date;
    night: SleepNightSummary | undefined;
    segments: DaySegment[];
    totalMinutes: number;
  }

  // indexBy keeps the last night per day; reversing keeps the first.
  const nightsByDay = $derived(
    indexBy(
      [...nights].reverse(),
      (night) => night.displayDate,
      (night) => night
    )
  );

  const dayRows = $derived.by<DayRow[]>(() => {
    return days.map((day) => {
      const night = nightsByDay.get(day);
      let cumulative = 0;
      const segments: DaySegment[] = SLEEP_COMPOSITION_SEGMENTS.map((seg) => {
        const minutes = night?.[seg.key] ?? 0;
        const y0 = cumulative;
        cumulative += minutes;
        return {
          key: seg.key,
          label: sleepLaneLabel(seg.lane),
          lane: seg.lane,
          minutes,
          y0,
          y1: cumulative,
        };
      });
      return {
        dayKey: day,
        date: localDayStart(day),
        night,
        segments,
        totalMinutes: cumulative,
      };
    });
  });

  const hasUnspecified = $derived(nights.some((n) => (n.unspecifiedMinutes ?? 0) > 0));
  const visibleSegments = $derived(
    SLEEP_COMPOSITION_SEGMENTS.filter((seg) => seg.key !== "unspecifiedMinutes" || hasUnspecified)
  );

  const yMaxMinutes = $derived.by(() => {
    const max = Math.max(0, ...dayRows.map((r) => r.totalMinutes));
    if (max === 0) return 8 * 60;
    return Math.ceil((max + 30) / 60) * 60;
  });

  const xTickKeys = $derived.by(() => {
    const n = dayRows.length;
    if (n === 0) return [];
    const step = Math.max(1, Math.ceil(n / 8));
    return dayRows.filter((_, i) => i % step === 0).map((r) => r.dayKey);
  });

  function formatDayTick(key: string): string {
    const row = dayRows.find((r) => r.dayKey === key);
    if (!row) return "";
    return formatShortDate(row.date);
  }

  /** Navigate to a night's drill-down using the backend's authoritative display date. */
  function navigateToNight(row: DayRow | undefined) {
    if (!row?.night?.displayDate) return;
    goto(resolve("/(authenticated)/reports/sleep/[date]", { date: row.night.displayDate }));
  }

  function handleKeydown(e: KeyboardEvent, row: DayRow) {
    if (!row.night) return;
    if (e.key === Key.Enter || e.key === Key.Space) {
      e.preventDefault();
      navigateToNight(row);
    }
  }

  interface ReferenceRow {
    label: string;
    lane: string;
    meanPct: number | undefined;
    band?: { min: number; max: number };
  }

  const referenceRows = $derived.by<ReferenceRow[]>(() => [
    {
      label: sleepLaneLabel("deep"),
      lane: SLEEP_COMPOSITION_SEGMENTS[0].lane,
      meanPct: meanDeepPct,
      band:
        referenceRanges?.deepMin != null && referenceRanges?.deepMax != null
          ? { min: referenceRanges.deepMin, max: referenceRanges.deepMax }
          : undefined,
    },
    {
      label: sleepLaneLabel("rem"),
      lane: SLEEP_COMPOSITION_SEGMENTS[1].lane,
      meanPct: meanRemPct,
      band:
        referenceRanges?.remMin != null && referenceRanges?.remMax != null
          ? { min: referenceRanges.remMin, max: referenceRanges.remMax }
          : undefined,
    },
  ]);
</script>

<div class="@container grid gap-6 @2xl:grid-cols-[2fr_1fr]">
  <div>
    <div class="h-72 w-full">
      {#if dayRows.length > 0}
        <Chart
          data={dayRows}
          x="dayKey"
          xScale={scaleBand().paddingInner(0.25).paddingOuter(0.1)}
          y={(d: DayRow) => d.totalMinutes}
          yScale={scaleLinear()}
          yDomain={[0, yMaxMinutes]}
          padding={{ top: 10, right: 8, bottom: 30, left: 40 }}
          tooltipContext={{ mode: "manual" }}
        >
          {#snippet children({ context })}
            {@const xBandScale = bandScale(context.xScale)}
            <Svg>
              <Axis
                placement="left"
                rule
                grid
                ticks={4}
                format={(v: number) => `${Math.round(v / 60)}h`}
              />
              <Axis placement="bottom" rule ticks={xTickKeys} format={formatDayTick} />
              {#each dayRows as row (row.dayKey)}
                {@const xPos = xBandScale(row.dayKey) ?? 0}
                {@const bandwidth = xBandScale.bandwidth()}
                {#each row.segments as segment (segment.key)}
                  {#if segment.minutes > 0}
                    <Rect
                      x={xPos}
                      y={context.yScale(segment.y1)}
                      width={bandwidth}
                      height={Math.max(context.yScale(segment.y0) - context.yScale(segment.y1), 0)}
                      data-lane={segment.lane}
                      class="fill-lane {patternClass(laneTexture(segment.lane))}"
                      rx={2}
                    />
                  {/if}
                {/each}
              {/each}

              {#each dayRows as row (row.dayKey)}
                {@const xPos = xBandScale(row.dayKey) ?? 0}
                {@const bandwidth = xBandScale.bandwidth()}
                <Rect
                  x={xPos}
                  y={0}
                  width={bandwidth}
                  height={context.height}
                  fill="transparent"
                  role={row.night ? "link" : undefined}
                  tabindex={row.night ? 0 : undefined}
                  aria-label={
                    row.night ? `Sleep session on ${formatShortDate(row.date)}` : undefined
                  }
                  class={row.night ? "cursor-pointer" : undefined}
                  onpointermove={(e: PointerEvent) => context.tooltip?.show(e, row)}
                  onpointerleave={() => context.tooltip?.hide()}
                  onclick={() => navigateToNight(row)}
                  onkeydown={(e: KeyboardEvent) => handleKeydown(e, row)}
                />
              {/each}
            </Svg>

            <Tooltip.Root>
              {#snippet children({ data })}
                {@const row: DayRow = data}
                <Tooltip.Header
                  value={`${formatWeekdayLabel(row.date)}, ${formatShortDate(row.date)}`}
                />
                {#if row.night}
                  {@const night = row.night}
                  <Tooltip.List>
                    {#each row.segments as segment (segment.key)}
                      {#if segment.key !== "unspecifiedMinutes" || segment.minutes > 0}
                        <Tooltip.Item
                          label={segment.label}
                          value={formatMinutesDuration(segment.minutes)}
                          color="var(--lane-color)"
                          props={{ color: { "data-lane": segment.lane } }}
                        />
                      {/if}
                    {/each}
                    <Tooltip.Item
                      label="Awake"
                      value={formatMinutesDuration(night.awakeMinutes ?? 0)}
                    />
                    {#if night.sleepScore != null}
                      <Tooltip.Separator />
                      <Tooltip.Item
                        label="Sleep score"
                        value={`${Math.round(night.sleepScore)}${night.scoreSource === SleepScoreSource.Computed ? " (Estimated)" : ""}`}
                      />
                    {/if}
                    {#if night.overnightTirPct != null}
                      <Tooltip.Item
                        label="Overnight TIR"
                        value={wholePercent(night.overnightTirPct)}
                      />
                    {/if}
                  </Tooltip.List>
                {:else}
                  <div class="text-xs text-muted-foreground">No recorded night</div>
                {/if}
              {/snippet}
            </Tooltip.Root>
          {/snippet}
        </Chart>
      {/if}
    </div>

    <ChartKey
      class="mt-3 justify-start"
      items={visibleSegments.map((seg) => ({
        texture: laneTexture(seg.lane),
        label: sleepLaneLabel(seg.lane),
      }))}
    />
  </div>

  <!-- Stage composition reference panel -->
  <div class="space-y-4">
    {#each referenceRows as row (row.label)}
      <div class="space-y-1.5">
        <div class="flex items-center gap-2 text-sm">
          <span
            class="size-2.5 shrink-0 rounded-full bg-lane color-key"
            data-lane={row.lane}
          ></span>
          <span class="font-medium">{row.label}</span>
          <span class="ml-auto tabular-nums font-medium">
            {row.meanPct != null ? wholePercent(row.meanPct) : "\u2014"}
          </span>
        </div>
        {#if row.band}
          <div class="relative h-1.5 w-full rounded-full bg-muted forced-colors:border">
            <div
              class="absolute left-(--band-left) h-full w-(--band-w) rounded-full bg-muted-foreground/25 color-key forced-colors:bg-system-text/40"
              style:--band-left="{Math.min(row.band.min, 100)}%"
              style:--band-w="{Math.max(
                Math.min(row.band.max, 100) - Math.min(row.band.min, 100),
                0
              )}%"
            ></div>
            {#if row.meanPct != null}
              <div
                class="absolute top-1/2 left-(--mean-left) h-2.5 w-0.5 -translate-y-1/2 rounded-full bg-lane forced-colors:bg-system-text"
                data-lane={row.lane}
                style:--mean-left="{Math.min(Math.max(row.meanPct, 0), 100)}%"
              ></div>
            {/if}
          </div>
          <p class="text-xs text-muted-foreground">
            Typical range{referenceRanges?.label ? ` (${referenceRanges.label})` : ""}
            {wholePercentRange(row.band.min, row.band.max)}
          </p>
        {/if}
      </div>
    {/each}

    {#if deepMinutesDelta != null}
      <p class="text-xs text-muted-foreground">
        Deep sleep vs prior 7 nights:
        {deepMinutesDelta > 0 ? "+" : deepMinutesDelta < 0 ? "−" : "±"}{Math.abs(
          Math.round(deepMinutesDelta)
        )}m
      </p>
    {/if}
  </div>
</div>
