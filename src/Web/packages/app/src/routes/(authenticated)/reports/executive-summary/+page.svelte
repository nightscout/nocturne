<script lang="ts">
  import type { GlucosePercentiles } from "#lib/api/index.js";
  import {
    a1cDisplayValue,
    a1cLabel,
    a1cFigureUnit,
    formatA1cFigure,
    formatA1c,
  } from "#lib/utils/a1c-formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import { reportGoals } from "#lib/components/reports/report-goals.svelte.js";
  import { STRIP_FACTS } from "#lib/components/reports/goal-note.svelte.js";
  import { Progress } from "#lib/components/ui/progress/index.js";
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import Gauge from "@lucide/svelte/icons/gauge";
  import Target from "@lucide/svelte/icons/target";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import Shield from "@lucide/svelte/icons/shield";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import CircleCheck from "@lucide/svelte/icons/circle-check";
  import Activity from "@lucide/svelte/icons/activity";
  import BarChart3 from "@lucide/svelte/icons/chart-column";
  import Calendar from "@lucide/svelte/icons/calendar";
  import BookOpen from "@lucide/svelte/icons/book-open";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import ClinicalInsights from "#lib/components/reports/ClinicalInsights.svelte";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { TextureSwatch } from "@nocturne/charts/print";
  import { TargetStatus } from "@nocturne/api-client";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { readOverReportRange } from "#lib/hooks/report-range-read.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import {
    bgEdges,
    bgLabel,
    bgRange,
    formatMediumDateTime,
    formatNumber,
    typedPercent,
    wholePercent,
    onePlacePercent,
    bgText,
    percentFigure,
    percentOrDash,
  } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";

  // Format a nullable mg/dL value in the user's preferred units, or em dash if absent.
  const bgOr = (mgdl: number | undefined | null) => (mgdl != null ? bgText(mgdl) : "–");
  const percentileText = (
    percentiles: GlucosePercentiles | undefined,
    key: "p10" | "p25" | "p75" | "p90"
  ) => {
    const side = percentiles?.outsideSensorRange?.[key];
    return side ? shownGlucose(0, side) : bgOr(percentiles?.[key]);
  };

  const bgEdgesOr = (low: number | undefined | null, high: number | undefined | null) =>
    low != null && high != null ? bgEdges(low, high) : "–";

  const bgRangeOr = (low: number | undefined | null, high: number | undefined | null) =>
    low != null && high != null ? bgRange(low, high) : "–";

  // Get shared date params from context (set by reports layout)
  // Default: 14 days is standard for executive summary reports
  const reportsParams = requireDateParamsContext(14);

  // `date` carries the selected range so per-day figures divide by the days the user picked.
  const sent = documentAnswers();
  const readAnalytics = sent.over("getRangeAnalytics", getRangeAnalytics);
  const analysisResource = contextResource(
    () => readOverReportRange(reportsParams.dateRangeInput, readAnalytics, { sent }),
    { errorTitle: "Error loading executive summary", dateParams: reportsParams }
  );

  const goals = reportGoals();

  const analysis = $derived(analysisResource.current?.analysis);
  const readingCount = $derived(analysis?.basicStats?.count ?? 0);
  const lastUpdated = $derived(analysisResource.current?.dateRange?.lastUpdated);
  const dayCount = $derived(analysisResource.date.dayCount);
  const cvStatus = $derived(analysis?.clinicalAssessment?.cvAssessment?.status);
  const cvMeetsTarget = $derived(
    cvStatus == null || cvStatus === TargetStatus.NotAssessed
      ? undefined
      : cvStatus === TargetStatus.Met
  );
</script>

{#snippet targetState(target: string, met: boolean | undefined)}
  <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm">
    <span class="text-muted-foreground">{target}</span>
    {#if met != null}
      <span class="flex items-center gap-1 font-medium {met ? 'text-success' : 'text-warning'}">
        {#if met}
          <CircleCheck class="w-4 h-4" />
          Target met
        {:else}
          <AlertTriangle class="w-4 h-4" />
          Target not met
        {/if}
      </span>
    {/if}
  </div>
{/snippet}

{#if analysisResource.current}
  <div class="@container space-y-8">
    {#if analysis}
      {@const tir = analysis?.timeInRange?.percentages}
      {@const edges = analysis?.timeInRange?.thresholds}
      {@const dailyMinutes = analysis?.timeInRange?.averageDailyMinutes}
      {@const variability = analysis?.glycemicVariability}
      {@const stats = analysis?.basicStats}
      {@const quality = analysis?.dataQuality}
      {@const targets = analysis?.clinicalAssessment?.targets}

      <FigureStrip
        figures={[
          {
            label: "Time in range",
            value: percentOrDash(tir?.target, 0),
            note: goals.note(
              STRIP_FACTS.timeInRange,
              analysisResource.date,
              targets?.targetTIR != null ? `Target: ≥${typedPercent(targets.targetTIR)}` : undefined
            ),
            pin: goals.pin(STRIP_FACTS.timeInRange, tir?.target),
          },
          {
            label: "Below range",
            value: percentFigure(tir?.belowRange ?? 0, 1),
            note: goals.note(
              STRIP_FACTS.timeBelow,
              analysisResource.date,
              targets?.maxTBR != null ? `Target: <${typedPercent(targets.maxTBR)}` : undefined
            ),
            pin: goals.pin(STRIP_FACTS.timeBelow, tir?.belowRange),
          },
          {
            label: "Above range",
            value: percentFigure(tir?.aboveRange ?? 0, 1),
            note: goals.note(
              STRIP_FACTS.timeAbove,
              analysisResource.date,
              targets?.maxTAR != null ? `Target: <${typedPercent(targets.maxTAR)}` : undefined
            ),
            pin: goals.pin(STRIP_FACTS.timeAbove, tir?.aboveRange),
          },
          {
            label: a1cLabel(true),
            value: formatA1cFigure(variability?.estimatedA1cDisplay),
            unit: a1cFigureUnit(),
            note: variability?.a1cTarget
              ? `Target: <${formatA1c(variability.a1cTarget)}`
              : undefined,
          },
          {
            label: "CV",
            value: percentOrDash(variability?.coefficientOfVariation, 0),
            note: goals.note(
              STRIP_FACTS.cv,
              analysisResource.date,
              variability?.coefficientOfVariationTarget != null
                ? `Target: ≤${typedPercent(variability.coefficientOfVariationTarget)}`
                : undefined
            ),
            pin: goals.pin(STRIP_FACTS.cv, variability?.coefficientOfVariation),
          },
          {
            label: "Average",
            value: bgOr(stats?.mean),
            unit: bgLabel(),
            note: goals.note(
              STRIP_FACTS.mean,
              analysisResource.date,
              plural(dayCount, ["Over # day", "Over # days"])
            ),
            pin: goals.pin(STRIP_FACTS.mean, stats?.mean),
          },
        ]}
      />

      <SensorRangeNote share={analysis?.timeInRange?.outsideSensorRange} />

      <!-- Primary Metrics Grid -->
      <div class="grid grid-cols-1 @2xl:grid-cols-2 @4xl:grid-cols-3 gap-6">
        <!-- Time in Range - Featured -->
        <Card class="@2xl:col-span-2 @4xl:col-span-1 @4xl:row-span-2">
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <Target class="w-5 h-5 text-glucose-in-range-text" />
              Time in range
            </CardTitle>
            <CardDescription>
              Percentage of time in the consensus target range ({bgRangeOr(
                edges?.targetBottom,
                edges?.targetTop
              )})
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-6">
            <!-- Stacked Bar Chart -->
            <div class="h-32 w-full overflow-hidden">
              <TIRStackedChart percentages={tir} />
            </div>

            <!-- Duration Breakdown -->
            <div class="space-y-2 text-xs pt-4 border-t">
              <h4 class="font-medium text-sm">Time breakdown (per day avg)</h4>
              <div class="grid grid-cols-3 gap-2">
                <div class="flex flex-col">
                  <span class="text-glucose-in-range-text font-medium print:text-foreground">
                    In range
                  </span>
                  <span>
                    {formatMinutesDuration(dailyMinutes?.target ?? 0)}
                  </span>
                </div>
                <div class="flex flex-col">
                  <span class="text-glucose-low-text font-medium print:text-foreground">Low</span>
                  <span>
                    {formatMinutesDuration(dailyMinutes?.low ?? 0)}
                  </span>
                </div>
                <div class="flex flex-col">
                  <span class="text-glucose-high-text font-medium print:text-foreground">High</span>
                  <span>
                    {formatMinutesDuration(dailyMinutes?.high ?? 0)}
                  </span>
                </div>
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- Estimated A1C -->
        <Card>
          <CardHeader class="pb-2">
            <CardTitle class="flex items-center gap-2 text-base">
              <Gauge class="w-5 h-5" />
              {a1cLabel(true)}
            </CardTitle>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              {#if variability?.estimatedA1c != null}
                <div class="text-4xl font-semibold tabular-nums">
                  {formatA1c(variability.estimatedA1cDisplay)}
                </div>
                {@render targetState(
                  `Target: below ${formatA1c(variability.a1cTarget)}`,
                  a1cDisplayValue(variability.estimatedA1cMeetsTarget)
                )}
                <p class="text-sm text-muted-foreground mt-1">
                  Your care team sets your individual target.
                </p>
              {:else}
                <div class="text-lg font-medium text-muted-foreground">
                  No estimate for this window
                </div>
                <p class="text-sm text-muted-foreground mt-1">
                  An estimate needs enough readings to compute a mean glucose.
                </p>
              {/if}
              <ReliabilityBadge
                reliability={analysis?.reliability}
                timeZoneUnavailableReason={analysisResource.current?.timeZoneUnavailableReason}
              />
            </div>

            <div class="text-sm space-y-2 border-t pt-3">
              <p>
                <strong>What is {a1cLabel(true)}?</strong>
                This estimates what your lab {a1cLabel()} would be based on your average glucose.
              </p>
              <details class="text-xs">
                <DisclosureSummary size="xs">Clinical details</DisclosureSummary>
                <p class="mt-2 text-muted-foreground">
                  Uses the ADAG formula (NGSP %). {a1cLabel(true)} = (mean glucose in mmol/L + 2.59)
                  / 1.59. Based on mean glucose of {bgOr(stats?.mean)} {bgLabel()} over
                  {plural(dayCount, ["# day", "# days"])}.
                </p>
              </details>
            </div>
          </CardContent>
        </Card>

        <!-- Glucose Variability -->
        <Card>
          <CardHeader class="pb-2">
            <CardTitle class="flex items-center gap-2 text-base">
              <TrendingUp class="w-5 h-5" />
              Glucose stability
            </CardTitle>
          </CardHeader>
          <CardContent class="space-y-4">
            {#if variability?.coefficientOfVariation == null}
              <div class="text-lg font-medium text-muted-foreground">No data for this window</div>
            {:else}
              <div class="text-xs text-muted-foreground">Coefficient of variation</div>
              <div class="text-4xl font-semibold tabular-nums">
                {wholePercent(variability.coefficientOfVariation)}
              </div>
              {#if variability.coefficientOfVariationTarget != null}
                {@render targetState(
                  `Target: ≤${typedPercent(variability.coefficientOfVariationTarget)}`,
                  cvMeetsTarget
                )}
              {/if}
            {/if}

            <p class="text-sm text-muted-foreground">
              Lower means steadier glucose with fewer ups and downs.
            </p>

            <!-- Additional variability metrics -->
            <dl class="m-0 divide-y divide-border border-t text-sm">
              <div class="flex justify-between py-2">
                <dt class="text-muted-foreground">Standard deviation</dt>
                <dd class="m-0 font-medium tabular-nums">
                  {bgOr(stats?.standardDeviation)}
                  {bgLabel()}
                </dd>
              </div>
              <div class="flex justify-between py-2">
                <dt class="text-muted-foreground">MAGE</dt>
                <dd class="m-0 font-medium tabular-nums">
                  {bgOr(variability?.meanAmplitudeGlycemicExcursions)}
                  {bgLabel()}
                </dd>
              </div>
            </dl>
          </CardContent>
        </Card>
      </div>

      <!-- Safety Metrics Row -->
      <div class="grid grid-cols-1 @3xl:grid-cols-2 print:grid-cols-2 gap-6">
        <!-- Hypoglycemia -->
        <Card>
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <AlertTriangle class="w-5 h-5 text-glucose-very-low-text" />
              Low glucose events
            </CardTitle>
            <CardDescription>
              Time spent below {bgOr(edges?.low)}
              {bgLabel()}
              {#if targets?.maxTBR != null}(target: &lt;{typedPercent(targets.maxTBR)}){/if}
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <div class="space-y-1 text-sm tabular-nums">
                <div class="flex items-center gap-2">
                  <TextureSwatch texture="very-low" />
                  <span>&lt;{bgOr(edges?.veryLow)}: {onePlacePercent(tir?.veryLow ?? 0)}</span>
                </div>
                <div class="flex items-center gap-2">
                  <TextureSwatch texture="low" />
                  <span>
                    {bgEdgesOr(edges?.veryLow, edges?.low)}: {onePlacePercent(tir?.low ?? 0)}
                  </span>
                </div>
              </div>
            </div>

            <!-- Episodes count if available -->
            {#if analysis?.timeInRange?.episodes}
              <div class="border-t pt-3 text-sm">
                <div class="flex justify-between">
                  <span class="text-muted-foreground">Low episodes</span>
                  <span class="font-medium tabular-nums">
                    {analysis.timeInRange.episodes.belowRange ?? 0}
                  </span>
                </div>
              </div>
            {/if}

            {#if targets?.maxTBR != null}
              <div class="text-sm text-muted-foreground">
                Target for time below {bgOr(edges?.low)} {bgLabel()} is under
                {typedPercent(targets.maxTBR)}.
              </div>
            {/if}
          </CardContent>
        </Card>

        <!-- Hyperglycemia -->
        <Card>
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <TrendingUp class="w-5 h-5 text-glucose-high-text" />
              High glucose events
            </CardTitle>
            <CardDescription>
              Time spent above {bgOr(edges?.high)}
              {bgLabel()}
              {#if targets?.maxTAR != null}(target: &lt;{typedPercent(targets.maxTAR)}){/if}
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <div class="space-y-1 text-sm tabular-nums">
                <div class="flex items-center gap-2">
                  <TextureSwatch texture="high" />
                  <span>
                    {bgEdgesOr(edges?.high, edges?.veryHigh)}: {onePlacePercent(tir?.high ?? 0)}
                  </span>
                </div>
                <div class="flex items-center gap-2">
                  <TextureSwatch texture="very-high" />
                  <span>&gt;{bgOr(edges?.veryHigh)}: {onePlacePercent(tir?.veryHigh ?? 0)}</span>
                </div>
              </div>
            </div>

            <div class="text-sm text-muted-foreground">
              {#if targets?.maxTAR != null}
                Target for time above {bgOr(edges?.high)} {bgLabel()} is under
                {typedPercent(targets.maxTAR)}.
              {/if}
              The AGP report shows the times of day when highs occur most.
            </div>
          </CardContent>
        </Card>
      </div>

      <!-- Clinical Insights -->
      <ClinicalInsights {analysis} showClinicalNotes={true} maxInsights={3} />

      <!-- Data Quality & Statistics -->
      <div class="grid grid-cols-1 @3xl:grid-cols-2 print:grid-cols-2 gap-6">
        <!-- Glucose Statistics -->
        <Card>
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <Activity class="w-5 h-5" />
              Glucose statistics
            </CardTitle>
          </CardHeader>
          <CardContent>
            <dl class="m-0 divide-y divide-border text-sm">
              {#each
                [
                  { label: "Average", value: stats?.mean, side: undefined },
                  {
                    label: "Median",
                    value: stats?.median,
                    side: stats?.percentiles?.outsideSensorRange?.p50,
                  },
                  { label: "Lowest", value: stats?.min, side: stats?.minOutsideSensorRange },
                  { label: "Highest", value: stats?.max, side: stats?.maxOutsideSensorRange },
                ] as { label, value, side } (label)
              }
                <div class="flex items-baseline justify-between py-2">
                  <dt class="text-muted-foreground">{label}</dt>
                  <dd class="m-0 font-semibold tabular-nums">
                    {#if side && value != null}
                      {shownGlucose(value, side)}
                    {:else}
                      {bgOr(value)}
                      <span class="text-xs font-normal text-muted-foreground">{bgLabel()}</span>
                    {/if}
                  </dd>
                </div>
              {/each}
            </dl>

            <!-- Percentiles -->
            <div class="mt-4 pt-4 border-t">
              <h4 class="text-sm font-medium mb-3">Glucose distribution</h4>
              <div class="grid grid-cols-4 gap-2 text-xs text-center">
                <div>
                  <div class="font-medium">
                    {percentileText(stats?.percentiles, "p10")}
                  </div>
                  <div class="text-muted-foreground">10th %ile</div>
                </div>
                <div>
                  <div class="font-medium">
                    {percentileText(stats?.percentiles, "p25")}
                  </div>
                  <div class="text-muted-foreground">25th %ile</div>
                </div>
                <div>
                  <div class="font-medium">
                    {percentileText(stats?.percentiles, "p75")}
                  </div>
                  <div class="text-muted-foreground">75th %ile</div>
                </div>
                <div>
                  <div class="font-medium">
                    {percentileText(stats?.percentiles, "p90")}
                  </div>
                  <div class="text-muted-foreground">90th %ile</div>
                </div>
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- Data Quality -->
        <Card>
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <Shield class="w-5 h-5" />
              Data quality
            </CardTitle>
            <CardDescription>How complete is your CGM data?</CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div class="flex items-center justify-between">
              <span class="text-sm">CGM active time</span>
              <span class="font-bold">
                {quality?.cgmActivePercent == null ? "–" : wholePercent(quality.cgmActivePercent)}
              </span>
            </div>
            <Progress value={quality?.cgmActivePercent ?? 0} max={100} class="h-2" />

            {#if (quality?.cgmActivePercent ?? 0) < 70}
              <div class="text-sm text-muted-foreground">
                <AlertTriangle class="w-4 h-4 inline mr-1 text-warning" />
                Limited data can affect report accuracy.
              </div>
            {/if}
            <p class="text-xs text-muted-foreground">
              Target: at least 70% CGM active time over 14 days. The statistics on this page are
              most reliable at 90% or above.
            </p>

            <div class="grid grid-cols-2 gap-4 text-sm pt-2 border-t">
              <div>
                <div class="font-medium">{formatNumber(readingCount)}</div>
                <div class="text-xs text-muted-foreground">Total readings</div>
              </div>
              <div>
                <div class="font-medium">{dayCount}</div>
                <div class="text-xs text-muted-foreground">Days analyzed</div>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>

      <nav class="flex flex-wrap gap-2 print:hidden" aria-label="More reports">
        <Button href="/reports/agp" variant="outline" size="sm"><BarChart3 />AGP Report</Button>
        <Button href="/reports/readings" variant="outline" size="sm"><Calendar />Day-by-Day</Button>
        <Button href="/reports/treatments" variant="outline" size="sm">
          <Activity />Treatments
        </Button>
        <Button href="/reports" variant="ghost" size="sm"><BookOpen />All reports</Button>
      </nav>
    {/if}

    <!-- Footer -->
    <div class="text-xs text-muted-foreground text-center space-y-1 print:mt-8">
      {#if lastUpdated}
        <p class="print:hidden">Report generated: {formatMediumDateTime(new Date(lastUpdated))}</p>
      {/if}
      <p class="text-muted-foreground/60">
        This report is for informational purposes. Always consult your healthcare provider for
        medical decisions.
      </p>
    </div>
  </div>
{/if}

<style>
  @media print {
    :global(body) {
      font-size: 12px;
    }
  }
</style>
