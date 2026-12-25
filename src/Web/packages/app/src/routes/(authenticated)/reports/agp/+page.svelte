<script lang="ts">
  import type { ChartThresholdsDto } from "@nocturne/api-client";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import TemplateChart from "#lib/components/reports/TemplateChart.svelte";
  import { openAsCustomQuery } from "#lib/components/reports/custom/workspace/open-as-custom.js";
  import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { dayReport } from "#lib/components/dashboard/glucose-chart/day-in-review.js";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import GoalPin from "#lib/components/goals/GoalPin.svelte";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import { reportGoals } from "#lib/components/reports/report-goals.svelte.js";
  import { STRIP_FACTS } from "#lib/components/reports/goal-note.svelte.js";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { sparklineEntries } from "#lib/components/calendar/sparkline-entry.js";
  import GlucoseSparkline from "#lib/components/calendar/GlucoseSparkline.svelte";
  import { daysGlucoseCeiling } from "#lib/utils/days-glucose-ceiling.js";
  import { formatCalendarDate } from "#lib/components/calendar/calendar-date.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { getReportDays, getReportSubject } from "#lib/api/reports.remote.js";
  import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
  import { DiabetesPopulation } from "#lib/api/index.js";
  import { readOverReportRange } from "#lib/hooks/report-range-read.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { setReportPrintPreparation } from "#lib/components/reports/print/report-print.svelte.js";
  import {
    bgLabel,
    bgText,
    formatLocale,
    formatMediumDateRange,
    formatNumber,
    onePlacePercent,
    typedPercent,
    wholePercent,
    percentFigure,
    percentOrDash,
  } from "#lib/utils/formatting.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { useReportMenuLinks } from "#lib/hooks/report-slots.svelte.js";
  import LayoutDashboard from "@lucide/svelte/icons/layout-dashboard";

  const reportsParams = requireDateParamsContext(14);

  // The AGP states the standard's own targets, so it is judged against the fixed consensus ranges
  // whatever the person's target group.
  const sent = documentAnswers();
  const readAnalytics = sent.over("getRangeAnalytics", getRangeAnalytics);
  const readDays = sent.over("getReportDays", getReportDays);
  const analysisResource = contextResource(
    () =>
      readOverReportRange(
        reportsParams.dateRangeInput,
        (window) => readAnalytics({ ...window, population: DiabetesPopulation.Type1Adult }),
        { sent }
      ),
    {
      errorTitle: "Error loading AGP report",
      dateParams: reportsParams,
    }
  );

  const subject = getReportSubject();
  const dailyProfiles = $derived(readDays(reportsParams.dateRangeInput));
  setReportPrintPreparation(async () => {
    if (!dailyProfiles.current) await Promise.allSettled([dailyProfiles.refresh()]);
  });

  const goals = reportGoals();
  const openedReport = $derived(dayReport());

  /** The builder is a member's, and reads the reports a member may read. */
  const canOpenAsCustom = $derived(
    !!page.data.user && satisfiesAllScopes(page.data.effectivePermissions ?? [], ["reports.read"])
  );
  const openAsCustomHref = $derived(
    resolve("/(authenticated)/reports/custom/new") +
      openAsCustomQuery("agp", {
        from: reportsParams.fromDay,
        to: reportsParams.toDay,
      })
  );
  useReportMenuLinks(() =>
    canOpenAsCustom
      ? [{ label: "Open as custom report", href: openAsCustomHref, icon: LayoutDashboard }]
      : []
  );

  const analysis = $derived(analysisResource.current?.analysis);
  const edges = $derived(analysis?.timeInRange?.thresholds);
  const tir = $derived(analysis?.timeInRange?.percentages ?? {});
  const targets = $derived(analysis?.clinicalAssessment?.targets);
  const hasReadings = $derived((analysis?.basicStats?.count ?? 0) > 0);
  const range = $derived(analysisResource.date);

  const name = $derived(subject.current?.name ?? null);
  const dateOfBirth = $derived(subject.current?.dateOfBirth ?? null);

  const percent = (value: number | undefined) => (value == null ? "–" : wholePercent(value));
  const lessThan = (goal: number | undefined) =>
    goal == null ? undefined : `Goal: less than ${typedPercent(goal)}`;

  /**
   * The bands top to bottom, as the AGP stacks them. A combined goal follows the two bands it adds.
   * Each edge is worded as the statistics count it: a reading at the target's top or bottom is in
   * target.
   */
  const bands = $derived(
    edges
      ? [
          {
            key: "veryHigh",
            label: "Very high",
            range: `Above ${bgText(edges.veryHigh!)} ${bgLabel()}`,
            value: tir.veryHigh,
            goal: lessThan(targets?.maxTARVeryHigh),
          },
          {
            key: "high",
            label: "High",
            range: `Above ${bgText(edges.targetTop!)} to ${bgText(edges.veryHigh!)} ${bgLabel()}`,
            value: tir.high,
          },
          {
            key: "above",
            label: "High and very high",
            value: tir.aboveRange,
            goal: lessThan(targets?.maxTAR),
            personal: goals.note(STRIP_FACTS.timeAbove, range),
            pin: goals.pin(STRIP_FACTS.timeAbove, hasReadings ? tir.aboveRange : undefined),
            combined: true,
          },
          {
            key: "target",
            label: "Target",
            range: `${bgText(edges.targetBottom!)} to ${bgText(edges.targetTop!)} ${bgLabel()}`,
            value: tir.target,
            goal:
              targets?.targetTIR == null
                ? undefined
                : `Goal: ${typedPercent(targets.targetTIR)} or more`,
            detail: "Each 5% increase gives a clinical benefit.",
            personal: goals.note(STRIP_FACTS.timeInRange, range),
            pin: goals.pin(STRIP_FACTS.timeInRange, hasReadings ? tir.target : undefined),
          },
          {
            key: "low",
            label: "Low",
            range: `${bgText(edges.veryLow!)} to below ${bgText(edges.low!)} ${bgLabel()}`,
            value: tir.low,
          },
          {
            key: "veryLow",
            label: "Very low",
            range: `Below ${bgText(edges.veryLow!)} ${bgLabel()}`,
            value: tir.veryLow,
            goal: lessThan(targets?.maxTBRVeryLow),
          },
          {
            key: "below",
            label: "Low and very low",
            value: tir.belowRange,
            goal: lessThan(targets?.maxTBR),
            personal: goals.note(STRIP_FACTS.timeBelow, range),
            pin: goals.pin(STRIP_FACTS.timeBelow, hasReadings ? tir.belowRange : undefined),
            combined: true,
          },
        ]
      : []
  );

  const meanGoal = $derived(
    glucoseUnits.current === "mmol" ? targets?.targetMeanGlucoseMmol : targets?.targetMeanGlucose
  );

  const metrics = $derived([
    {
      label: "Average glucose",
      value:
        hasReadings && analysis?.basicStats?.mean != null ? bgText(analysis.basicStats.mean) : "–",
      unit: bgLabel(),
      note: meanGoal == null ? undefined : `Goal: less than ${formatNumber(meanGoal)} ${bgLabel()}`,
      detail: goals.note(STRIP_FACTS.mean, range),
      pin: goals.pin(STRIP_FACTS.mean, hasReadings ? analysis?.basicStats?.mean : undefined),
    },
    {
      label: "Glucose management indicator (GMI)",
      value:
        hasReadings && analysis?.gmi?.value != null ? percentFigure(analysis.gmi.value, 1) : "–",
      note: lessThan(targets?.targetGmi),
    },
    {
      label: "Glucose variability (%CV)",
      value: percentOrDash(analysis?.glycemicVariability?.coefficientOfVariation, 1),
      note:
        targets?.targetCV == null ? undefined : `Goal: ${typedPercent(targets.targetCV)} or less`,
      detail: goals.note(STRIP_FACTS.cv, range),
      pin: goals.pin(
        STRIP_FACTS.cv,
        hasReadings ? analysis?.glycemicVariability?.coefficientOfVariation : undefined
      ),
    },
  ]);

  /**
   * The consensus band edges the statistics use, so each day is coloured as the time in range
   * counts it.
   */
  const consensusThresholds = $derived<ChartThresholdsDto | null>(
    edges
      ? {
          veryLow: edges.veryLow,
          low: edges.low,
          high: edges.high,
          veryHigh: edges.veryHigh,
          targetLow: edges.targetBottom,
          targetHigh: edges.targetTop,
        }
      : null
  );

  const days = $derived((dailyProfiles.current?.months ?? []).flatMap((month) => month.days ?? []));
  const dayGlucoseCeiling = $derived(daysGlucoseCeiling(days));
</script>

{#if analysisResource.current}
  <div class="@container space-y-6 print:space-y-1.5">
    <section
      aria-labelledby="agp-header"
      data-testid="agp-section"
      data-section="header"
      class="space-y-2"
    >
      <h2 id="agp-header" class="sr-only">Report details</h2>
      <dl
        class="grid grid-cols-2 gap-x-6 gap-y-2 text-sm @3xl:grid-cols-4 print:grid-cols-1 print:text-xs"
      >
        {#if name}
          <div class="print:hidden">
            <dt class="text-muted-foreground">Name</dt>
            <dd class="font-semibold">{name}</dd>
          </div>
        {/if}
        {#if dateOfBirth}
          <div class="print:hidden">
            <dt class="text-muted-foreground">Date of birth</dt>
            <dd>
              {formatCalendarDate(dateOfBirth.slice(0, 10), formatLocale(), {
                year: "numeric",
                month: "short",
                day: "numeric",
              })}
            </dd>
          </div>
        {/if}
        <div class="print:hidden">
          <dt class="text-muted-foreground">Period</dt>
          <dd>
            {formatMediumDateRange(range.from, range.to)} ({plural(range.dayCount, [
              "# day",
              "# days",
            ])})
          </dd>
        </div>
        <div class="print:flex print:gap-2">
          <dt class="text-muted-foreground">Time CGM active</dt>
          <dd class="font-semibold tabular-nums" data-testid="agp-cgm-active">
            {analysis?.dataQuality?.cgmActivePercent != null
              ? onePlacePercent(analysis.dataQuality.cgmActivePercent)
              : "–"}
          </dd>
        </div>
      </dl>
      <ReliabilityBadge
        reliability={analysis?.reliability}
        timeZoneUnavailableReason={analysisResource.current?.timeZoneUnavailableReason}
      />
    </section>

    <div class="grid grid-cols-1 gap-6 @3xl:grid-cols-2 print:grid-cols-2 print:gap-3">
      <section
        aria-labelledby="agp-time-in-ranges"
        data-testid="agp-section"
        data-section="time-in-ranges"
      >
        <Card size="compactPrint" class="h-full">
          <CardHeader class="print:px-3">
            <CardTitle>
              <h2 id="agp-time-in-ranges">Time in ranges</h2>
            </CardTitle>
          </CardHeader>
          <CardContent class="flex gap-4 print:gap-3 print:px-3">
            <div class="h-60 w-12 shrink-0 print:h-40 print:w-8">
              <TIRStackedChart percentages={tir} showLabels={false} tightRange={false} />
            </div>
            <dl
              class="flex min-w-0 flex-1 flex-col justify-between gap-1 text-sm print:gap-0 print:text-xs"
              data-testid="agp-bands"
            >
              {#each bands as band (band.key)}
                <div
                  class={band.combined ? "border-l-2 border-border pl-2 text-muted-foreground" : ""}
                  data-testid="agp-band"
                  data-band={band.key}
                >
                  <div class="flex flex-wrap items-baseline justify-between gap-x-2">
                    <dt>
                      <span class={band.combined ? "" : "font-medium"}>
                        {band.label}
                      </span>
                      {#if band.range}
                        <span class="text-xs text-muted-foreground" data-testid="agp-band-range">
                          {band.range}
                        </span>
                      {/if}
                    </dt>
                    <dd class="font-semibold tabular-nums" data-testid="agp-band-value">
                      {percent(hasReadings ? band.value : undefined)}
                    </dd>
                  </div>
                  {#if band.goal}
                    <p
                      class="text-xs text-muted-foreground print:text-2xs"
                      data-testid="agp-band-goal"
                    >
                      {band.goal}
                    </p>
                  {/if}
                  {#if band.detail}
                    <p class="text-xs text-muted-foreground print:text-2xs">
                      {band.detail}
                    </p>
                  {/if}
                  {#if band.personal}
                    <p class="text-xs text-muted-foreground print:text-2xs">
                      {band.personal}
                    </p>
                  {/if}
                  {#if band.pin}<GoalPin goal={band.pin} decorative size="sm" class="mt-1" />{/if}
                </div>
              {/each}
            </dl>
          </CardContent>
          <CardContent class="print:px-3">
            <p class="text-xs text-muted-foreground print:text-2xs">
              Each 1% of time in range is about 15 minutes in a day.
            </p>
          </CardContent>
        </Card>
      </section>

      <section
        aria-labelledby="agp-glucose-metrics"
        data-testid="agp-section"
        data-section="glucose-metrics"
        class="space-y-2"
      >
        <h2 id="agp-glucose-metrics" class="text-base font-semibold">Glucose metrics</h2>
        <FigureStrip figures={metrics} />
        <SensorRangeNote share={analysis?.timeInRange?.outsideSensorRange} />
      </section>
    </div>

    <section aria-labelledby="agp-profile" data-testid="agp-section" data-section="profile">
      <Card size="compactPrint">
        <CardHeader class="print:px-3">
          <CardTitle>
            <h2 id="agp-profile">Ambulatory glucose profile (AGP)</h2>
          </CardTitle>
          <CardDescription>
            The glucose of all days in the period, shown on one day from midnight to midnight. It
            shows the median, the 25th to 75th percentiles and the 5th to 95th percentiles.
          </CardDescription>
        </CardHeader>
        <CardContent class="w-full print:px-3">
          <TemplateChart template="agp" panels={["profile"]} range={reportsParams.dateRangeInput} />
        </CardContent>
      </Card>
    </section>

    <section
      aria-labelledby="agp-daily-profiles"
      data-testid="agp-section"
      data-section="daily-profiles"
    >
      <Card size="compactPrint">
        <CardHeader class="print:px-3">
          <CardTitle>
            <h2 id="agp-daily-profiles">Daily glucose profiles</h2>
          </CardTitle>
          <CardDescription>Each day from midnight to midnight.</CardDescription>
        </CardHeader>
        <CardContent class="print:px-3">
          {#if dailyProfiles.error && !dailyProfiles.current}
            <p class="text-sm" role="alert">
              {remoteErrorMessage(dailyProfiles.error, "Could not get the days. Try again.")}
            </p>
          {:else if !dailyProfiles.current}
            <Skeleton class="h-36 w-full print:h-20" />
          {:else if dailyProfiles.current.timeZoneUnavailableReason}
            <p class="text-sm text-muted-foreground">
              <TimeZoneNote reason={dailyProfiles.current.timeZoneUnavailableReason}>
                The days cannot be shown.
              </TimeZoneNote>
            </p>
          {:else}
            <ol class="grid grid-cols-7 gap-1" data-testid="agp-days">
              {#each days as day (day.date)}
                <li class="min-w-0" data-testid="agp-day">
                  <!-- eslint-disable svelte/no-navigation-without-resolve -- dayReport resolves it -->
                  <a
                    href={openedReport?.href(day.date!)}
                    class="group block rounded-sm focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                    data-testid="agp-day-link"
                  >
                    <!-- eslint-enable svelte/no-navigation-without-resolve -->
                    <p class="truncate text-2xs text-muted-foreground group-hover:text-foreground">
                      {formatCalendarDate(day.date!, formatLocale(), {
                        weekday: "short",
                        day: "numeric",
                      })}
                    </p>
                    <div
                      class="relative h-16 rounded-sm border border-border group-hover:border-primary print:h-6"
                    >
                      {#if day.entries?.length && consensusThresholds}
                        <GlucoseSparkline
                          entries={sparklineEntries(day.entries)}
                          day={{
                            startMills: day.timestamp ?? 0,
                            endMills: day.endTimestamp ?? 0,
                          }}
                          thresholds={consensusThresholds}
                          ceiling={dayGlucoseCeiling}
                          rangeBand
                        />
                      {:else}
                        <p
                          class="flex h-full items-center justify-center text-2xs text-muted-foreground"
                        >
                          No data
                        </p>
                      {/if}
                    </div>
                  </a>
                </li>
              {/each}
            </ol>
          {/if}
        </CardContent>
      </Card>
    </section>
  </div>
{/if}
