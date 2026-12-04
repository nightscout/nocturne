<script lang="ts">
  import {
    a1cLabel,
    a1cUnitLabel,
    formatA1cValue,
  } from "#lib/utils/a1c-formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import BarChart3 from "@lucide/svelte/icons/chart-column";
  import Calendar from "@lucide/svelte/icons/calendar";
  import Target from "@lucide/svelte/icons/target";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import HelpCircle from "@lucide/svelte/icons/circle-question-mark";
  import TemplateChart from "#lib/components/reports/TemplateChart.svelte";
  import { openAsCustomQuery } from "#lib/components/reports/custom/workspace/open-as-custom.js";
  import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import { reportGoals } from "#lib/components/reports/report-goals.svelte.js";
  import { STRIP_FACTS } from "#lib/components/reports/goal-note.svelte.js";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import { bg, bgLabel, bgRange, formatMediumDateTime, formatNumber, formatNumericDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { rangeSummaryResources } from "#lib/hooks/range-summary-resources.js";

  // Get shared date params from context (set by reports layout)
  // Default: 14 days is the standard AGP report period
  const reportsParams = requireDateParamsContext(14);

  // `date` carries the selected range so the header and footer never disagree with the query.
  const { analysis: analysisResource, count: countResource } = rangeSummaryResources(reportsParams, {
    errorTitle: "Error loading AGP report",
    registration: "combined",
  });

  const goals = reportGoals();

  /** The builder is a member's, and reads the reports a member may read. */
  const canOpenAsCustom = $derived(!!page.data.user && satisfiesAllScopes(page.data.effectivePermissions ?? [], ["reports.read"]));
  const openAsCustomHref = $derived(
    resolve("/(authenticated)/reports/custom/new") + openAsCustomQuery("agp", { from: reportsParams.fromDay, to: reportsParams.toDay }),
  );

  const readingCount = $derived(countResource.current?.readingCount ?? 0);
  const analysis = $derived(analysisResource.current?.analysis);
  const edges = $derived(analysis?.timeInRange?.thresholds);
  const lastUpdated = $derived(analysisResource.current?.dateRange?.lastUpdated);
  const startDate = $derived(analysisResource.date.from);
  const endDate = $derived(analysisResource.date.to);
  const dayCount = $derived(analysisResource.date.dayCount);
</script>

{#if analysisResource.current && countResource.current}
<div class="@container space-y-8">
  <!-- Header with AGP Explanation -->
  <div class="space-y-4">
    <div class="flex items-center justify-between flex-wrap gap-4">
      <div class="print:hidden">
        <p class="text-muted-foreground">
          Your typical daily glucose pattern: a standardized clinical report
        </p>
      </div>
      <div class="flex items-center gap-2 print:hidden">
        <Button
          href="/reports/executive-summary"
          variant="outline"
          size="sm"
        >
          Summary
          <ArrowRight class="w-4 h-4" />
        </Button>
      </div>
    </div>

    <!-- Period info -->
    <div class="flex items-center gap-2 text-sm text-muted-foreground">
      <Calendar class="w-4 h-4 print:hidden" />
      <span class="print:hidden">
        {formatNumericDate(startDate)} – {formatNumericDate(endDate)}
      </span>
      <span class="text-muted-foreground/50 print:hidden">•</span>
      <span class="print:hidden">{plural(dayCount, ["# day", "# days"])}</span>
      <span class="text-muted-foreground/50 print:hidden">•</span>
      <span>{formatNumber(readingCount)} readings</span>
    </div>
  </div>

  <!-- What is AGP - Educational Card -->
  <Card variant="info">
    <CardHeader class="pb-3">
      <CardTitle class="flex items-center gap-2 text-base">
        <HelpCircle class="w-5 h-5 text-info" />
        What is an AGP?
      </CardTitle>
    </CardHeader>
    <CardContent size="sm" class="space-y-2">
      <p>
        The <strong>ambulatory glucose profile</strong>
        shows what a "typical" day looks like for your glucose levels. It overlays
        all your daily readings to reveal consistent patterns.
      </p>
      <details class="text-muted-foreground">
        <summary class="cursor-pointer text-info hover:underline">
          How to read this chart
        </summary>
        <div class="mt-2 space-y-2 pl-4 border-l border-info/30">
          <p>
            <strong>The dark line</strong>
            is your median (middle) glucose at each hour. It shows what happens most often.
          </p>
          <p>
            <strong>The darker shaded area</strong>
            (25th-75th percentile) shows where you are 50% of the time.
          </p>
          <p>
            <strong>The lighter shaded area</strong>
            (10th-90th percentile) shows where you are 80% of the time.
          </p>
          <p>
            <strong>The shaded band</strong>
            {#if edges?.targetBottom != null && edges.targetTop != null}
              ({bgRange(edges.targetBottom, edges.targetTop)})
            {/if}
            is the consensus target range. The consensus target
            is at least 70% of time in this range.
          </p>
        </div>
      </details>
    </CardContent>
  </Card>

  <!-- Key Metrics Row -->
  {#if analysis}
    {@const tir = analysis.timeInRange?.percentages ?? {}}
    {@const stats = analysis.basicStats ?? {}}
    {@const variability = analysis.glycemicVariability ?? {}}

    <FigureStrip
      figures={[
        { label: "Time in range", value: tir.target?.toFixed(0) ?? "–", unit: "%", note: goals.note(STRIP_FACTS.timeInRange, analysisResource.date, "Target: ≥70%") },
        { label: "Average", value: stats.mean ? String(bg(stats.mean)) : "–", unit: bgLabel(), note: goals.note(STRIP_FACTS.mean, analysisResource.date) },
        { label: a1cLabel(true), value: formatA1cValue(variability.estimatedA1cDisplay), unit: a1cUnitLabel(), note: "From mean glucose", },
        { label: "CV", value: variability.coefficientOfVariation?.toFixed(0) ?? "–", unit: "%", note: goals.note(STRIP_FACTS.cv, analysisResource.date, variability.coefficientOfVariationTarget != null ? `Target: ≤${variability.coefficientOfVariationTarget}%` : undefined) },
        { label: "Below range", value: ((tir.low ?? 0) + (tir.veryLow ?? 0)).toFixed(1), unit: "%", note: goals.note(STRIP_FACTS.timeBelow, analysisResource.date, "Target: <4%") },
        { label: "Above range", value: ((tir.high ?? 0) + (tir.veryHigh ?? 0)).toFixed(1), unit: "%", note: goals.note(STRIP_FACTS.timeAbove, analysisResource.date, "Target: <25%") },
      ]}
    />

    <ReliabilityBadge
      reliability={analysis?.reliability}
      timeZoneUnavailableReason={analysisResource.current?.timeZoneUnavailableReason}
    />

    <!-- Main AGP Chart -->
    <Card>
      <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-2">
        <div class="space-y-1.5">
          <CardTitle class="flex items-center gap-2">
            <BarChart3 class="w-5 h-5" />
            Glucose pattern (24-hour overlay)
          </CardTitle>
          <CardDescription>
            Median glucose with percentile bands showing your typical daily
            pattern
          </CardDescription>
        </div>
        {#if canOpenAsCustom}
          <Button href={openAsCustomHref} variant="outline" size="sm" class="print:hidden" data-testid="open-as-custom-report">
            Open as custom report
          </Button>
        {/if}
      </CardHeader>
      <CardContent class="w-full">
        <TemplateChart template="agp" panels={["profile"]} range={reportsParams.dateRangeInput} />
      </CardContent>
    </Card>

    <!-- Time in Range Visual -->
    <div class="grid grid-cols-1 @3xl:grid-cols-2 print:grid-cols-2 gap-6 print:gap-4">
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Target class="w-5 h-5 text-glucose-in-range" />
            Time in range distribution
          </CardTitle>
          <CardDescription>
            How your time is distributed across glucose ranges
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4 py-4 h-48">
          <TIRStackedChart percentages={tir} />
        </CardContent>
      </Card>

      <!-- Key Patterns / Insights -->
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <TrendingUp class="w-5 h-5" />
            Measured against consensus targets
          </CardTitle>
          <CardDescription>
            Each figure from this window next to the international consensus
            target for it
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          {@const observations = [
            {
              label: "Time in target range",
              value: tir.target,
              format: (v: number) => `${v.toFixed(0)}%`,
              target: "at least 70%",
            },
            {
              label: "Coefficient of variation (CV)",
              value: variability.coefficientOfVariation,
              format: (v: number) => `${v.toFixed(0)}%`,
              target:
                variability.coefficientOfVariationTarget != null
                  ? `${variability.coefficientOfVariationTarget}% or below`
                  : undefined,
            },
            {
              label: edges?.low != null ? `Time below ${bg(edges.low)} ${bgLabel()}` : "Time below range",
              value:
                tir.low != null || tir.veryLow != null
                  ? (tir.low ?? 0) + (tir.veryLow ?? 0)
                  : undefined,
              format: (v: number) => `${v.toFixed(1)}%`,
              target: "under 4%",
            },
          ]}
          {#each observations as observation (observation.label)}
            <div
              class="flex flex-wrap items-baseline justify-between gap-2 border-b pb-3 last-of-type:border-b-0"
            >
              <div>
                <p class="font-medium">{observation.label}</p>
                {#if observation.target}
                  <p class="text-sm text-muted-foreground">
                    Consensus target: {observation.target}
                  </p>
                {/if}
              </div>
              <p class="text-lg font-semibold tabular-nums">
                {observation.value != null
                  ? observation.format(observation.value)
                  : "No data"}
              </p>
            </div>
          {/each}
          <p class="text-xs text-muted-foreground">
            The percentile bands above show when in the day variation and
            excursions occur.
          </p>
        </CardContent>
      </Card>
    </div>
  {/if}

  <Separator class="print:hidden" />

  <!-- Clinical Context Footer -->
  <Card variant="muted">
    <CardContent class="pt-6">
      <div class="grid grid-cols-1 @3xl:grid-cols-2 print:grid-cols-2 gap-6 text-sm">
        <div>
          <h4 class="font-semibold mb-2">About this report</h4>
          <p class="text-muted-foreground">
            The AGP is a standardized report format recommended by diabetes
            organizations worldwide. It shows how glucose varies across a typical
            day.
          </p>
        </div>
        <div>
          <h4 class="font-semibold mb-2">For healthcare providers</h4>
          <p class="text-muted-foreground">
            This AGP follows international consensus guidelines. The modal day
            view with 10th-90th percentile bands helps identify variability
            patterns and timing of excursions.
          </p>
        </div>
      </div>
    </CardContent>
  </Card>

  <div class="text-xs text-muted-foreground text-center print:hidden">
    Data from {formatNumericDate(startDate)} – {formatNumericDate(endDate)}.
    {#if lastUpdated}
      Last updated {formatMediumDateTime(new Date(lastUpdated))}.
    {/if}
  </div>
</div>
{/if}
