<script lang="ts">
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import { SleepScoreSource } from "#lib/api/index.js";
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { getSingleNightByDate } from "#lib/api/generated/sleepReports.generated.remote.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import FigureStrip, { type Figure } from "#lib/components/reports/FigureStrip.svelte";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import Hypnogram from "#lib/components/reports/sleep/single-night/Hypnogram.svelte";
  import StageCompositionCard from "#lib/components/reports/sleep/single-night/StageCompositionCard.svelte";
  import DawnPhenomenonCard from "#lib/components/reports/sleep/single-night/DawnPhenomenonCard.svelte";
  import BiometricsCard from "#lib/components/reports/sleep/single-night/BiometricsCard.svelte";
  import OvernightLowsCard from "#lib/components/reports/sleep/single-night/OvernightLowsCard.svelte";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import {
    bgLabel,
    formatLocale,
    time,
    toDate,
    bgText,
    percentFigure,
  } from "#lib/utils/formatting.js";
  import { setReportPrintMeta } from "#lib/components/reports/print/report-print.svelte.js";

  const date = $derived(page.params.date ?? "");

  const readNight = documentAnswers().over("getSingleNightByDate", ({ date }: { date: string }) =>
    getSingleNightByDate(date)
  );
  const nightResource = contextResource(() => readNight({ date }), {
    errorTitle: "Error loading night report",
  });

  const report = $derived(nightResource.current);
  const session = $derived(report?.session);
  const startTime = $derived(toDate(session?.startTime));
  const endTime = $derived(toDate(session?.endTime));

  const formatNightDate = (options: Intl.DateTimeFormatOptions) =>
    startTime
      ? new Intl.DateTimeFormat(formatLocale(), {
          weekday: "long",
          month: "long",
          day: "numeric",
          ...options,
        }).format(startTime)
      : "";
  const dateDisplay = $derived(formatNightDate({}));
  // Paper is read away from the app's own date context, so its period names the year.
  const printedDate = $derived(formatNightDate({ year: "numeric" }));

  const durationLabel = $derived(
    startTime && endTime
      ? formatMinutesDuration(Math.round((endTime.getTime() - startTime.getTime()) / 60000))
      : ""
  );

  const sourceLabel = $derived.by(() => {
    if (!session?.source) return "";
    return session.sourceDevice ? `${session.source} · ${session.sourceDevice}` : session.source;
  });

  const timeSpan = $derived(startTime && endTime ? `${time(startTime)} – ${time(endTime)}` : "");
  const subtitleDetail = $derived([durationLabel, sourceLabel].filter(Boolean).join(" · "));

  setReportPrintMeta(() => ({
    period: printedDate && timeSpan ? { label: `${printedDate}, ${timeSpan}` } : undefined,
  }));

  const scoreBadgeLabel = $derived(
    report?.scoreSource === SleepScoreSource.Device ? "Device" : "Estimated"
  );

  const timeAsleepMinutes = $derived.by(() => {
    const b = report?.stageBreakdown;
    if (!b) return null;
    return Math.max(0, (b.totalMinutes ?? 0) - (b.awakeMinutes ?? 0));
  });

  // Overnight TIR is left to the stacked chart below, which already labels every band.
  const figures = $derived.by((): Figure[] => {
    const list: Figure[] = [];
    if (report?.score != null) {
      list.push({
        label: "Sleep score",
        value: Math.round(report.score).toString(),
        note: scoreBadgeLabel,
      });
    }
    if (timeAsleepMinutes != null) {
      list.push({ label: "Time asleep", value: formatMinutesDuration(timeAsleepMinutes) });
    }
    if (session?.efficiency != null) {
      list.push({
        label: "Efficiency",
        value: percentFigure(session.efficiency, 0),
      });
    }
    return list;
  });

  const tirPercentages = $derived.by(() => {
    const tir = report?.overnightTir;
    if (!tir) return undefined;
    return {
      veryLow: tir.veryLowPct ?? 0,
      low: tir.lowPct ?? 0,
      target: tir.inRangePct ?? 0,
      high: tir.highPct ?? 0,
      veryHigh: tir.veryHighPct ?? 0,
    };
  });
</script>

{#if report && session}
  <div class="@container space-y-6">
    <div>
      <a
        href={resolve("/(authenticated)/reports/sleep")}
        class="inline-flex items-center gap-1.5 text-sm text-muted-foreground transition-colors hover:text-foreground print:hidden"
      >
        <ArrowLeft class="h-4 w-4" />
        Sleep & overnight
      </a>
      <p class="mt-2 text-lg font-semibold print:hidden">{dateDisplay}</p>
      {#if timeSpan}
        <!-- The printed header's period already carries the time span. -->
        <p class="text-muted-foreground tabular-nums">
          <span class="print:hidden">{timeSpan} ·</span>{subtitleDetail}
        </p>
      {/if}
    </div>

    {#if figures.length > 0}
      <FigureStrip {figures} />
    {/if}

    {#if startTime && endTime}
      <Card>
        <CardHeader>
          <CardTitle>Hypnogram</CardTitle>
        </CardHeader>
        <CardContent>
          <Hypnogram
            stages={session.stages}
            {startTime}
            {endTime}
            dawnPhenomenon={report.dawnPhenomenon}
          />
        </CardContent>
      </Card>
    {/if}

    <div class="grid gap-6 @lg:grid-cols-2">
      <Card class="@container">
        <CardHeader>
          <CardTitle>Overnight time in range</CardTitle>
        </CardHeader>
        <CardContent class="space-y-3">
          {#if tirPercentages}
            <div class="flex h-64 justify-center @sm:h-72">
              <TIRStackedChart percentages={tirPercentages} />
            </div>
            <p class="text-center text-sm text-muted-foreground tabular-nums">
              Mean {bgText(report.overnightTir?.meanBg ?? 0)}
              {bgLabel()}
            </p>
            <SensorRangeNote share={report.overnightTir?.outsideSensorRange} class="text-center" />
          {:else}
            <p class="text-sm text-muted-foreground">No CGM data overlapped this session</p>
          {/if}
        </CardContent>
      </Card>

      {#if tirPercentages}
        <OvernightLowsCard lows={report.hypoEvents ?? []} />
      {/if}

      <StageCompositionCard breakdown={report.stageBreakdown} />

      {#if report.dawnPhenomenon}
        <DawnPhenomenonCard dawnPhenomenon={report.dawnPhenomenon} />
      {/if}

      <BiometricsCard
        avgHeartRate={session.avgHeartRate}
        minHeartRate={session.minHeartRate}
        avgHrv={session.avgHrv}
        avgBreathRate={session.avgBreathRate}
        avgSpo2={session.avgSpo2}
      />
    </div>
  </div>
{/if}
