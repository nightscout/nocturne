<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import {
    Card,
    CardAction,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import Moon from "@lucide/svelte/icons/moon";
  import CalendarRange from "@lucide/svelte/icons/calendar-range";
  import {
    Actogram,
    formatActogramDay,
    type ActogramRowContext,
  } from "#lib/components/actogram/index.js";
  import {
    MS_PER_HOUR,
    HOURS_PER_ROW,
    type ActogramPoint,
  } from "#lib/components/actogram/actogram.js";
  import { getSleepTrends } from "#lib/api/reports.remote.js";
  import { useActogramReport } from "#lib/hooks/actogram-report.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { resolve } from "$app/paths";
  import { bgDelta, bgLabel, wholePercent, percentFigure } from "#lib/utils/formatting.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import FigureStrip, { type Figure } from "#lib/components/reports/FigureStrip.svelte";
  import SleepCompositionChart from "#lib/components/reports/sleep/SleepCompositionChart.svelte";
  import SleepWeeklyBreakdown from "#lib/components/reports/sleep/SleepWeeklyBreakdown.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { SleepSource } from "#lib/api/index.js";
  import { laneForStage, laneTexture, type SleepLane } from "#lib/utils/sleep-stages.js";
  import { sleepLaneLabel } from "#lib/utils/sleep-stage-labels.svelte.js";
  import { patternClass } from "@nocturne/charts/core";
  import { useSearchParams } from "runed/kit";
  import { z } from "zod";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { plural } from "#lib/utils/plural.js";

  const VISIBLE_DAYS = 14;

  const report = useActogramReport("Error loading sleep report");
  const { params: reportsParams, resource: actogramResource, sent } = report;

  /**
   * "All sources" is a frontend-only sentinel; omitted from the request when selected. Held in the
   * URL so a filtered report can be refreshed and shared.
   */
  const viewParams = useSearchParams(
    z.object({ source: z.enum(SleepSource).nullable().default(null) }),
    { showDefaults: false, noScroll: true }
  );
  const sourceFilter = $derived<SleepSource | "all">(viewParams.source ?? "all");

  const sourceOptions: { value: SleepSource | "all"; label: string }[] = [
    { value: "all", label: "All sources" },
    { value: SleepSource.Apple, label: "Apple" },
    { value: SleepSource.Google, label: "Google" },
    { value: SleepSource.Fitbit, label: "Fitbit" },
    { value: SleepSource.Oura, label: "Oura" },
    { value: SleepSource.Garmin, label: "Garmin" },
    { value: SleepSource.Samsung, label: "Samsung" },
    { value: SleepSource.Manual, label: "Manual" },
  ];

  const sourceLabel = $derived(
    sourceOptions.find((o) => o.value === sourceFilter)?.label ?? "All sources"
  );

  // Summary tiles + composition chart come from the backend trends report,
  // fetched over the user-selected (unpadded) range so tiles/coverage/chart
  // reflect exactly the picker range — unlike the actogram, which loads the
  // padded window for double-plot context.
  const readSleepTrends = sent.over("getSleepTrends", getSleepTrends);
  const trendsResource = contextResource(
    () =>
      readSleepTrends({
        ...reportsParams.dateRangeInput,
        source: sourceFilter === "all" ? undefined : sourceFilter,
      }),
    { errorTitle: "Error loading sleep report" }
  );

  // Convert sleep spans into ActogramPoints (use midpoint of each span)
  // Each point carries startMills and endMills for rectangle rendering
  const sleepPoints = $derived(
    (actogramResource.current?.sleepSpans ?? []).map((s) => ({
      mills: s.startMills,
      startMills: s.startMills,
      endMills: s.endMills,
      state: s.state,
    }))
  );

  function sleepSpanOf(point: ActogramPoint) {
    const { startMills, endMills, state } = point;
    return {
      startMills: typeof startMills === "number" ? startMills : point.mills,
      endMills: typeof endMills === "number" ? endMills : point.mills,
      state: typeof state === "string" ? state : "",
    };
  }

  function actogramLaneLabel(lane: SleepLane): string {
    return lane === "unspecified" ? "Asleep (unstaged)" : sleepLaneLabel(lane);
  }

  const actogramLegend = $derived.by(() => {
    const lanes = new Set(sleepPoints.map((p) => laneForStage(String(p.state ?? ""))));
    const legendLanes: SleepLane[] = ["deep", "rem", "light", "awake", "unspecified"];
    return legendLanes
      .filter((lane) => lanes.has(lane))
      .map((lane) => ({ texture: laneTexture(lane), label: actogramLaneLabel(lane) }));
  });

  // BG data as GlucosePoints
  const bgPoints = $derived(
    (actogramResource.current?.glucoseData ?? []).map((g) => ({
      mills: g.mills,
      sgv: g.sgv,
      color: g.color,
    }))
  );

  const sleepSummary = $derived(trendsResource.current?.summary);
  const sleepNights = $derived(trendsResource.current?.nights ?? []);
  const sleepWeeks = $derived(trendsResource.current?.weeks ?? []);

  const hasActogramSleep = $derived(sleepPoints.length > 0);
  const hasTrendsNights = $derived((sleepSummary?.nightCount ?? 0) > 0);
  const fullyEmpty = $derived(!hasTrendsNights && !hasActogramSleep);
  const showCompositionCard = $derived(hasTrendsNights);

  function signedNumber(value: number, digits = 0): string {
    const abs = Math.abs(value);
    if (abs < (digits === 0 ? 0.5 : 0.05)) return "±0";
    const sign = value > 0 ? "+" : "−";
    return `${sign}${abs.toFixed(digits)}`;
  }

  function withDelta(caption: string, delta: string | null): string {
    return delta == null ? caption : `${caption} · ${delta} vs prior 7 nights`;
  }

  const priorWeek = $derived(sleepSummary?.last7dVsPrior7d);
  const scoreDelta = $derived(
    priorWeek?.scoreDelta == null ? null : signedNumber(priorWeek.scoreDelta)
  );
  const tirDelta = $derived(
    priorWeek?.tirDelta == null ? null : `${signedNumber(priorWeek.tirDelta)} pp`
  );
  const dawnDelta = $derived(
    priorWeek?.dawnRiseDelta == null ? null : `${bgDelta(priorWeek.dawnRiseDelta)} ${bgLabel()}`
  );

  const scoredNightsCount = $derived(sleepSummary?.scoredNightCount ?? 0);
  const scoreCaption = $derived.by(() => {
    const base = plural(scoredNightsCount, ["avg of # scored night", "avg of # scored nights"]);
    return sleepSummary?.includesEstimatedScore ? `${base} · includes estimated` : base;
  });

  const tirNightsCount = $derived(sleepSummary?.tirNightCount ?? 0);
  const tirCaption = $derived(plural(tirNightsCount, ["# night with CGM", "# nights with CGM"]));

  const nightsTrackedCaption = $derived(
    `${wholePercent(sleepSummary?.coveragePct ?? 0)} of nights`
  );
  const lowsCaption = $derived(`${wholePercent(sleepSummary?.nightsWithHypoPct ?? 0)} of nights`);

  const sleepFigures = $derived.by((): Figure[] => {
    const s = sleepSummary;
    const figures: Figure[] = [];
    if (hasTrendsNights) {
      figures.push({
        label: "Average sleep",
        value: formatMinutesDuration(s?.meanAsleepMinutes ?? 0),
        // @wc-include
        note: "per night",
      });
    }
    figures.push({
      label: "Nights tracked",
      value: `${s?.nightCount ?? 0} of ${s?.daysInRange ?? 0}`,
      unit: plural(s?.daysInRange ?? 0, ["night", "nights"]),
      note: nightsTrackedCaption,
    });
    if (s?.meanScore != null) {
      figures.push({
        label: "Sleep score",
        value: Math.round(s.meanScore).toString(),
        note: withDelta(scoreCaption, scoreDelta),
      });
    }
    if (s?.meanHrvMs != null) {
      figures.push({
        label: "HRV",
        value: Math.round(s.meanHrvMs).toString(),
        unit: "ms",
        // @wc-include
        note: "overnight average",
      });
    }
    return figures;
  });

  // meanTirPct is non-null exactly when overnight CGM data exists; hypo counts are only
  // meaningful on CGM nights, so the lows figure shares the TIR figure's gate.
  const overnightFigures = $derived.by((): Figure[] => {
    const s = sleepSummary;
    const figures: Figure[] = [];
    if (s?.meanTirPct != null) {
      figures.push({
        label: "Overnight TIR",
        value: percentFigure(s.meanTirPct, 0),
        note: withDelta(tirCaption, tirDelta),
      });
    }
    if (s?.meanDawnRiseMg != null) {
      figures.push({
        label: "Dawn rise",
        value: bgDelta(s.meanDawnRiseMg, true),
        unit: bgLabel(),
        note: withDelta(/* @wc-include */ "avg pre-wake change", dawnDelta),
      });
    }
    if (s?.meanTirPct != null) {
      figures.push({
        label: "Overnight lows",
        value: (s.totalHypoCount ?? 0).toString(),
        unit: plural(s.totalHypoCount ?? 0, ["low", "lows"]),
        note: lowsCaption,
      });
    }
    return figures;
  });
</script>

<div class="@container space-y-6">
  <div class="print:hidden">
    <p class="text-muted-foreground">Sleep patterns with overnight glucose overlay</p>
  </div>

  {#if fullyEmpty}
    <EmptyState
      art="crescent-moon"
      variant="card"
      title="No sleep data"
      headingLevel={2}
      body="Sleep sessions arrive from connected sources (Apple Health, Health Connect, Fitbit, Oura, Garmin, Samsung) or manual entries. If tracking started recently, try a larger date range."
    />
  {:else}
    <FigureStrip figures={sleepFigures} />
    {#if overnightFigures.length > 0}
      <FigureStrip figures={overnightFigures} />
    {/if}
    {#if trendsResource.current?.timeZoneUnavailableReason}
      <p class="text-sm text-muted-foreground">
        <TimeZoneNote reason={trendsResource.current.timeZoneUnavailableReason}>
          Days in range, the weekly breakdown, the composition chart and the actogram rows use UTC
          days.
        </TimeZoneNote>
      </p>
    {/if}

    {#if hasTrendsNights && sleepWeeks.length > 0}
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <CalendarRange class="h-5 w-5 text-report-lifestyle" />
            Weekly breakdown
          </CardTitle>
          <CardDescription class="print:hidden">
            Each tracked night links to its full report.
          </CardDescription>
        </CardHeader>
        <CardContent>
          <SleepWeeklyBreakdown weeks={sleepWeeks} nights={sleepNights} />
        </CardContent>
      </Card>
    {/if}

    {#if showCompositionCard}
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Moon class="h-5 w-5 text-report-lifestyle" />
            Sleep composition
          </CardTitle>
          {#if sourceFilter !== "all"}
            <CardDescription>
              Showing all {sourceLabel} sessions. Nights are not deduplicated across devices.
            </CardDescription>
          {:else}
            <CardDescription class="hidden print:block">Source: {sourceLabel}</CardDescription>
          {/if}
          <CardAction class="print:hidden">
            <Select.Root
              type="single"
              value={sourceFilter}
              onValueChange={(v) => (viewParams.source = enumValue(SleepSource, v) ?? null)}
            >
              <Select.Trigger class="w-36 @sm/card-header:w-44">
                {sourceLabel}
              </Select.Trigger>
              <Select.Content>
                {#each sourceOptions as opt (opt.value)}
                  <Select.Item value={opt.value} label={opt.label} />
                {/each}
              </Select.Content>
            </Select.Root>
          </CardAction>
        </CardHeader>
        <CardContent>
          <SleepCompositionChart
            nights={sleepNights}
            days={trendsResource.current?.days ?? []}
            meanDeepPct={sleepSummary?.meanDeepPct}
            meanRemPct={sleepSummary?.meanRemPct}
            referenceRanges={sleepSummary?.referenceRanges}
            deepMinutesDelta={sleepSummary?.last7dVsPrior7d?.deepMinutesDelta}
          />
        </CardContent>
      </Card>
    {/if}

    <Card class="print:break-inside-auto!">
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Moon class="h-5 w-5 text-report-lifestyle" />
          Sleep actogram
        </CardTitle>
      </CardHeader>
      <CardContent class="w-full overflow-x-auto print:overflow-visible">
        <Actogram
          data={sleepPoints}
          bgData={bgPoints}
          days={report.days}
          thresholds={actogramResource.current?.thresholds}
          glucoseMax={actogramResource.current?.glucoseMax}
          rowHeight={48}
          visibleCount={VISIBLE_DAYS}
          printCount={report.rangeDayCount}
          initialOffset={0}
          legend={actogramLegend}
        >
          {#snippet tooltipValue({ point })}
            {@const span = sleepSpanOf(point)}
            <div
              class="size-2 rounded-full bg-lane color-key"
              data-lane={laneForStage(span.state)}
            ></div>
            <span class="text-muted-foreground">Sleep</span>
            <span class="ml-auto font-medium">{actogramLaneLabel(laneForStage(span.state))}</span>
          {/snippet}
          {#snippet rowLabel({ day })}
            {#if sleepNights.some((night) => night.displayDate === day.date)}
              <a
                href={resolve("/(authenticated)/reports/sleep/[date]", { date: day.date })}
                class="block text-xs text-muted-foreground text-right pr-2 hover:text-foreground hover:underline"
              >
                {formatActogramDay(day)}
              </a>
            {:else}
              <span class="block text-xs text-muted-foreground text-right pr-2">
                {formatActogramDay(day)}
              </span>
            {/if}
          {/snippet}
          {#snippet row(ctx: ActogramRowContext)}
            {#each ctx.data as { point, hoursFromStart, isExtended }, i (i)}
              {@const span = sleepSpanOf(point)}
              {@const durationHours = (span.endMills - span.startMills) / MS_PER_HOUR}
              {@const x = ctx.xScale(new Date(ctx.day.startMills + hoursFromStart * MS_PER_HOUR))}
              {@const endHours = hoursFromStart + durationHours}
              {@const clampedEnd = Math.min(endHours, HOURS_PER_ROW)}
              {@const x2 = ctx.xScale(new Date(ctx.day.startMills + clampedEnd * MS_PER_HOUR))}
              {@const rectWidth = Math.max(x2 - x, 1)}
              <rect
                {x}
                y={4}
                width={rectWidth}
                height={ctx.height - 8}
                data-lane={laneForStage(span.state)}
                class={[
                  "fill-lane",
                  patternClass(laneTexture(laneForStage(span.state))),
                  !isExtended && "print:opacity-90",
                ]}
                opacity={isExtended ? 0.25 : 0.5}
              />
            {/each}
          {/snippet}
        </Actogram>
      </CardContent>
    </Card>
  {/if}
</div>
