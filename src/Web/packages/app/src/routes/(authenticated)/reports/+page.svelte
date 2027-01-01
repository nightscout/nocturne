<script lang="ts">
  import { a1cFigureUnit, a1cLabel, formatA1cFigure } from "#lib/utils/a1c-formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import PercentFigure from "#lib/components/reports/PercentFigure.svelte";
  import Gauge from "@lucide/svelte/icons/gauge";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import BarChart3 from "@lucide/svelte/icons/chart-column";
  import Calendar from "@lucide/svelte/icons/calendar";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import {
    Card,
    CardContent,
    CardHeader,
    CardTitle,
    CardDescription,
  } from "#lib/components/ui/card/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { page } from "$app/state";
  import {
    reportsOverviewScopes,
    reportViewer,
    visibleReportCategories,
  } from "#lib/navigation/report-navigation.svelte.js";
  import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { AmbulatoryGlucoseProfile } from "#lib/components/ambulatory-glucose-profile/index.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import {
    formatGlucoseRange,
    formatLocale,
    formatShortDate,
    getUnitLabel,
    typedPercent,
    wholePercent,
    bgText,
  } from "#lib/utils/formatting.js";
  import ResourceGuard from "#lib/components/reports/ResourceGuard.svelte";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { readOverReportRange } from "#lib/hooks/report-range-read.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { plural } from "#lib/utils/plural.js";

  // Get shared date params from context (set by reports layout)
  // Default: 14 days is standard for reports overview
  const reportsParams = requireDateParamsContext(14);

  const grantedScopes = $derived(page.data.effectivePermissions ?? []);
  const categories = $derived(visibleReportCategories(reportViewer(page.data)));
  const visibleHrefs = $derived(new Set(categories.flatMap((c) => c.reports).map((r) => r.href)));

  const canLoadSummary = $derived(satisfiesAllScopes(grantedScopes, reportsOverviewScopes));

  /**
   * Read in place of the analytics for a viewer whose scopes do not allow them: the 403 would
   * replace the page.
   */
  const withheld = { loading: false, error: null, current: undefined, refresh: () => {} };

  const sent = documentAnswers();
  const readAnalytics = sent.over("getRangeAnalytics", getRangeAnalytics);
  const analysisResource = contextResource(
    () =>
      canLoadSummary
        ? readOverReportRange(reportsParams.dateRangeInput, readAnalytics, { sent })
        : withheld,
    { dateParams: reportsParams }
  );

  const analysisData = $derived(analysisResource.current);
  const analysis = $derived(analysisData?.analysis);
  const readingCount = $derived(analysis?.basicStats?.count ?? 0);
  const averagedStats = $derived(analysisData?.averagedStats);
  const startDate = $derived(analysisResource.date.from);
  const endDate = $derived(analysisResource.date.to);
  const lastUpdated = $derived(analysisData?.dateRange?.lastUpdated);

  const units = $derived(glucoseUnits.current);
  const glucoseFormatting = $derived({
    unitLabel: getUnitLabel(units),
  });

  const tir = $derived(analysis?.timeInRange?.percentages);
  const consensusRange = $derived.by(() => {
    const served = analysis?.timeInRange?.thresholds;
    return served?.targetBottom != null && served.targetTop != null
      ? { low: served.targetBottom, high: served.targetTop }
      : undefined;
  });
  const variability = $derived(analysis?.glycemicVariability);
  const a1cShown = $derived.by(() => {
    const figure = formatA1cFigure(variability?.estimatedA1cDisplay);
    if (typeof figure !== "string") return { text: figure.text, unit: figure.sign };
    const unit = a1cFigureUnit();
    return { text: figure, unit: unit ? `\u00a0${unit}` : "" };
  });
  const stats = $derived(analysis?.basicStats);

  // Personal target range schedule, shown as an overlay on the clinical TIR chart alongside —
  // not instead of — the ATTD consensus bands. Absent when the tenant has no schedule
  // configured or the window has no readings. Markers are only drawn for single-entry
  // schedules: with a time-of-day-varying range, cumulative-time positions don't correspond
  // to glucose boundaries on the value-sorted bar, so those get the caption only.
  const personalRangeOverlay = $derived.by(() => {
    const personalRange = analysisData?.personalRange;
    if (!personalRange?.entries?.length) return undefined;
    const [firstEntry] = personalRange.entries;
    const singleEntry =
      personalRange.entries.length === 1 &&
      firstEntry.low !== undefined &&
      firstEntry.high !== undefined;
    const rangeLabel = singleEntry
      ? formatGlucoseRange(firstEntry.low!, firstEntry.high!, units)
      : // @wc-include
        "your schedule";
    return {
      belowPercent: singleEntry ? personalRange.belowRangePercent : undefined,
      abovePercent: singleEntry ? personalRange.aboveRangePercent : undefined,
      label: `Personal range: ${rangeLabel} · ${wholePercent(personalRange.inRangePercent ?? 0)} of time`,
    };
  });

  const CATEGORY_ICON_CLASS = {
    overview: "text-report-overview",
    patterns: "text-report-patterns",
    lifestyle: "text-report-lifestyle",
    treatment: "text-report-treatment",
    loop: "text-report-treatment",
  } as const;
</script>

{#snippet analysisSkeleton()}
  <div class="space-y-10" role="status" aria-label="Loading the range analysis">
    <Card size="flush">
      <div class="grid @3xl:grid-cols-[minmax(0,5fr)_minmax(0,7fr)]">
        <div class="flex flex-col gap-4 p-6">
          <Skeleton class="h-4 w-28" />
          <Skeleton class="h-64 w-full @sm:h-72" />
        </div>
        <div class="space-y-6 border-t border-border p-6 @3xl:border-t-0 @3xl:border-l">
          {#each Array(4) as _, i (i)}
            <Skeleton class="h-6 w-full" />
          {/each}
        </div>
      </div>
    </Card>
    <Card>
      <CardHeader>
        <Skeleton class="h-5 w-32" />
        <Skeleton class="mt-1 h-4 w-56 max-w-full" />
      </CardHeader>
      <CardContent>
        <Skeleton class="h-64 w-full" />
      </CardContent>
    </Card>
  </div>
{/snippet}

<div class="@container mx-auto max-w-6xl space-y-10 px-3 py-6 @md:px-6">
  <header class="flex flex-col gap-4 @3xl:flex-row @3xl:items-end @3xl:justify-between">
    <div>
      <h1 class="text-3xl font-bold tracking-tight">Reports</h1>
      <div class="mt-1 text-muted-foreground tabular-nums">
        {formatShortDate(startDate)} – {formatShortDate(endDate, true)}
        {#if canLoadSummary && !analysisResource.error}
          ·
          {#if analysisData}
            {plural(readingCount, ["# reading", "# readings"])}
          {:else}
            <Skeleton
              class="inline-block h-4 w-20 align-middle"
              role="status"
              aria-label="Loading the reading count"
            />
          {/if}
        {/if}
      </div>
    </div>
    <div class="flex flex-wrap gap-2">
      {#if visibleHrefs.has("/reports/executive-summary")}
        <Button href="/reports/executive-summary">
          <Gauge />
          Executive summary
        </Button>
      {/if}
      {#if visibleHrefs.has("/reports/agp")}
        <Button href="/reports/agp" variant="outline">
          <BarChart3 />
          AGP report
        </Button>
      {/if}
      {#if visibleHrefs.has("/reports/readings")}
        <Button href="/reports/readings" variant="outline">
          <Calendar />
          Day-by-Day
        </Button>
      {/if}
    </div>
  </header>

  {#if canLoadSummary}
    <ResourceGuard
      loading={analysisResource.loading}
      error={analysisResource.error}
      hasData={analysisResource.current !== undefined}
      refreshing={analysisResource.loading && analysisResource.current !== undefined}
      onRetry={() => analysisResource.refresh()}
      retryLabel="Try again to load the analysis"
      loadingSnippet={analysisSkeleton}
      compact
    >
      <div class="space-y-10">
        {#if analysis}
          {@const tirValue = tir?.target}
          {@const tirGoal = analysis.clinicalAssessment?.targets?.targetTIR}
          <Card size="flush">
            <div class="grid @3xl:grid-cols-[minmax(0,5fr)_minmax(0,7fr)]">
              <div class="flex flex-col gap-4 p-6">
                <h2 class="text-sm font-medium text-muted-foreground">Time in range</h2>
                {#if tirValue != null}
                  <div class="h-64 @sm:h-72">
                    <TIRStackedChart
                      percentages={tir}
                      personalRange={personalRangeOverlay}
                      thresholds={consensusRange}
                    />
                  </div>
                {:else}
                  <p class="text-xl text-muted-foreground">No data</p>
                {/if}
                {#if tirGoal != null}
                  <p class="text-sm text-muted-foreground">
                    Consensus target: at least {typedPercent(tirGoal)} of time in range.
                  </p>
                {/if}
                {#if analysisData?.timeZoneUnavailableReason}
                  <p class="text-sm text-muted-foreground">
                    <TimeZoneNote reason={analysisData.timeZoneUnavailableReason}>
                      Time in a personal target range that changes through the day is not shown.
                      Days of data are counted on UTC days.
                    </TimeZoneNote>
                  </p>
                {/if}
                <SensorRangeNote share={analysis?.timeInRange?.outsideSensorRange} />
                {#if analysis?.reliability?.meetsReliabilityCriteria === false}
                  <ReliabilityBadge reliability={analysis.reliability} />
                {/if}
              </div>

              <dl
                class="m-0 divide-y divide-border border-t border-border @3xl:border-t-0 @3xl:border-l"
              >
                <div class="flex items-baseline justify-between gap-4 px-6 py-4">
                  <dt class="text-sm text-muted-foreground">Average glucose</dt>
                  <dd class="m-0 text-lg font-semibold tabular-nums">
                    {stats?.mean ? bgText(stats.mean, units) : "–"}
                    <span class="text-sm font-normal text-muted-foreground">
                      {glucoseFormatting.unitLabel}
                    </span>
                  </dd>
                </div>
                <div class="flex items-baseline justify-between gap-4 px-6 py-4">
                  <dt class="text-sm text-muted-foreground">{a1cLabel(true)}</dt>
                  <dd class="m-0 text-lg font-semibold tabular-nums">
                    {a1cShown.text}<span class="text-sm font-normal text-muted-foreground">
                      {a1cShown.unit}
                    </span>
                  </dd>
                </div>
                <div class="flex items-baseline justify-between gap-4 px-6 py-4">
                  <dt class="text-sm text-muted-foreground">Coefficient of variation</dt>
                  <dd class="m-0 text-lg font-semibold tabular-nums">
                    <PercentFigure value={variability?.coefficientOfVariation} digits={0} />
                  </dd>
                </div>
                <div class="flex items-baseline justify-between gap-4 px-6 py-4">
                  <dt class="text-sm text-muted-foreground">Time below range</dt>
                  <dd class="m-0 text-lg font-semibold tabular-nums">
                    <PercentFigure value={(tir?.low ?? 0) + (tir?.veryLow ?? 0)} digits={1} />
                  </dd>
                </div>
              </dl>
            </div>
          </Card>

          <Card>
            <CardHeader class="flex flex-row items-start justify-between gap-4">
              <div>
                <CardTitle>Typical day</CardTitle>
                <CardDescription>Glucose over 24 hours, across the whole range</CardDescription>
              </div>
              <Button href="/reports/agp" variant="ghost" size="sm">
                Full report
                <ArrowRight />
              </Button>
            </CardHeader>
            <CardContent>
              <div class="h-64">
                <AmbulatoryGlucoseProfile
                  {averagedStats}
                  thresholds={analysis?.timeInRange?.thresholds}
                  personalTarget={analysisData?.personalTargetSteps}
                />
              </div>
            </CardContent>
          </Card>
        {:else if !analysisResource.loading}
          <EmptyState
            art="report-pages"
            variant="dashed"
            title="No data in this range"
            headingLevel={2}
            body="There are not enough glucose readings between these dates to summarize. Choose a longer date range."
          />
        {/if}
      </div>
    </ResourceGuard>
  {/if}

  <section class="grid gap-x-12 gap-y-10 @3xl:grid-cols-2" aria-label="All reports">
    {#each categories as category (category.id)}
      {@const CategoryIcon = category.icon}
      <div>
        <div class="mb-1 flex items-center gap-2">
          <CategoryIcon class="size-5 {CATEGORY_ICON_CLASS[category.id]}" aria-hidden="true" />
          <h2 class="text-lg font-semibold">{category.title}</h2>
        </div>
        <p class="mb-3 text-sm text-muted-foreground">{category.subtitle}</p>
        <ul class="m-0 list-none divide-y divide-border border-y border-border p-0">
          {#each category.reports as report (report.href)}
            <li>
              {#if report.status === "available"}
                <!-- eslint-disable svelte/no-navigation-without-resolve -- report.href is a literal in-app path from report-navigation.svelte.ts -->
                <a
                  href={report.href}
                  class="group/report -mx-2 flex items-center gap-3 rounded-md px-2 py-3 transition-colors hover:bg-accent/50"
                >
                  <div class="min-w-0 flex-1">
                    <div class="font-medium text-foreground">{report.title}</div>
                    <div class="text-sm text-muted-foreground">{report.description}</div>
                  </div>
                  <ChevronRight
                    class="size-4 shrink-0 text-muted-foreground transition-transform group-hover/report:translate-x-0.5"
                    aria-hidden="true"
                  />
                </a>
                <!-- eslint-enable svelte/no-navigation-without-resolve -->
              {:else}
                <div class="flex items-center gap-3 py-3">
                  <div class="min-w-0 flex-1">
                    <div class="font-medium text-muted-foreground">{report.title}</div>
                    <div class="text-sm text-muted-foreground">Coming soon</div>
                  </div>
                </div>
              {/if}
            </li>
          {/each}
        </ul>
      </div>
    {/each}
  </section>

  <footer class="space-y-1 text-sm text-muted-foreground">
    {#if lastUpdated}
      <p class="tabular-nums">
        Last updated
        {new Date(lastUpdated).toLocaleTimeString(formatLocale(), {
          hour: "2-digit",
          minute: "2-digit",
        })}
      </p>
    {/if}
    <p class="text-xs">
      This report is for informational purposes. Always consult your healthcare provider for medical
      advice.
    </p>
  </footer>
</div>
