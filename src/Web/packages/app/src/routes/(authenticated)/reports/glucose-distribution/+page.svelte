<script lang="ts">
  import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { a1cLabel, formatA1c, formatGmi } from "#lib/utils/a1c-formatting.js";
  import { PieChart, Text } from "layerchart";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
  import { readOverReportRange } from "#lib/hooks/report-range-read.js";
  import HourlyGlucoseDistributionChart from "#lib/components/reports/HourlyGlucoseDistributionChart.svelte";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import ChartKey from "#lib/components/charts/print/ChartKey.svelte";
  import { TextureSwatch } from "@nocturne/charts/print";
  import { CHART_TEXTURES, patternClass, type GlucoseRange } from "@nocturne/charts/core";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import {
    bgLabel,
    formatShortDate,
    onePlacePercent,
    wholePercent,
    bgText,
  } from "#lib/utils/formatting.js";
  import { useSearchParams } from "runed/kit";
  import { z } from "zod";
  import { plural } from "#lib/utils/plural.js";

  const reportsParams = requireDateParamsContext(14);

  const sent = documentAnswers();
  const reportsResource = contextResource(
    () =>
      readOverReportRange(
        reportsParams.dateRangeInput,
        sent.over("getRangeAnalytics", getRangeAnalytics),
        { sent }
      ),
    {
      errorTitle: "Error loading glucose distribution",
    }
  );

  // In the URL so the chart the user is looking at can be refreshed and shared.
  const viewParams = useSearchParams(
    z.object({ tightRange: z.enum(["show", "hide"]).nullable().default(null) }),
    { showDefaults: false, noScroll: true }
  );
  const showTightRange = $derived(viewParams.tightRange !== "hide");

  const rangeStats = $derived.by(() => {
    const tir = reportsResource.current?.analysis?.timeInRange?.percentages;

    const range = (key: string, texture: GlucoseRange, value: number) => ({
      key,
      texture,
      color: CHART_TEXTURES[texture].color,
      value,
      props: { class: patternClass(texture) },
    });

    return [
      range("Very low", "very-low", tir?.veryLow ?? 0),
      range("Low", "low", tir?.low ?? 0),
      ...(showTightRange
        ? [
            range("Tight range", "tight-range", tir?.tightTarget ?? 0),
            range("In range", "in-range", (tir?.target ?? 0) - (tir?.tightTarget ?? 0)),
          ]
        : [range("In range", "in-range", tir?.target ?? 0)]),
      range("High", "high", tir?.high ?? 0),
      range("Very high", "very-high", tir?.veryHigh ?? 0),
    ];
  });

  const tirPercentage = $derived(
    reportsResource.current?.analysis?.timeInRange?.percentages?.target ?? 0
  );

  /** No readings in the window means nothing on this page has been measured. */
  const hasReadings = $derived((reportsResource.current?.analysis?.basicStats?.count ?? 0) > 0);

  const overallStats = $derived.by(() => {
    const analysis = reportsResource.current?.analysis;
    const basicStats = analysis?.basicStats;
    const glycemicVariability = analysis?.glycemicVariability;

    return {
      totalReadings: basicStats?.count ?? 0,
      mean: basicStats?.mean ?? 0,
      median: basicStats?.median ?? 0,
      medianSide: basicStats?.percentiles?.outsideSensorRange?.p50,
      stdDev: basicStats?.standardDeviation ?? 0,
      gvi: glycemicVariability?.glycemicVariabilityIndex ?? null,
      pgs: glycemicVariability?.patientGlycemicStatus ?? null,
      meanTotalDailyChange: glycemicVariability?.meanTotalDailyChange ?? null,
      timeInFluctuation: glycemicVariability?.timeInFluctuation ?? null,
    };
  });

  const dateRangeDisplay = $derived.by(() => {
    const dateRange = reportsResource.current?.dateRange;
    if (!dateRange) return "";
    return `${formatShortDate(dateRange.from, true)} – ${formatShortDate(dateRange.to, true)}`;
  });
</script>

{#if reportsResource.current}
  {@const report = reportsResource.current}
  <div class="@container space-y-6">
    <header class="print:hidden">
      <p class="text-sm text-muted-foreground">
        {dateRangeDisplay} • {plural(overallStats.totalReadings ?? 0, ["# reading", "# readings"])}
      </p>
    </header>

    {#if !hasReadings}
      <EmptyState
        art="report-pages"
        variant="card"
        title="No readings in this date range"
        body="Distribution, {a1cLabel(
          true
        )} estimation and variability statistics need glucose readings to be calculated. Try a wider date range."
      />
    {:else}
      <FigureStrip
        figures={[
          { label: "Mean", value: bgText(overallStats.mean), unit: bgLabel() },
          {
            label: "Median",
            value: shownGlucose(overallStats.median, overallStats.medianSide),
            unit: overallStats.medianSide ? undefined : bgLabel(),
          },
          { label: "Std dev", value: bgText(overallStats.stdDev), unit: bgLabel() },
          { label: "Readings", value: String(overallStats.totalReadings) },
        ]}
      />
      <SensorRangeNote share={report.analysis?.timeInRange?.outsideSensorRange} />

      <div class="grid gap-6 @3xl:grid-cols-2 print:grid-cols-2">
        <Card.Root>
          <Card.Header>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <Card.Title class="text-lg">Distribution chart</Card.Title>
              <Button
                variant="ghost"
                size="sm"
                class="print:hidden"
                onclick={() => (viewParams.tightRange = showTightRange ? "hide" : "show")}
              >
                {showTightRange ? "Hide" : "Show"} tight range
              </Button>
            </div>
          </Card.Header>
          <Card.Content>
            <div class="flex flex-col items-center">
              {#if rangeStats.some((d) => d.value > 0)}
                <ChartSummary
                  text={`Ring chart of the time in each glucose range: ${rangeStats.map((s) => `${s.key} ${wholePercent(s.value)}`).join(", ")}.`}
                />
                <div class="h-[300px] w-full">
                  <PieChart
                    data={rangeStats}
                    value="value"
                    cRange={rangeStats.map((s) => s.color)}
                    innerRadius={-60}
                    cornerRadius={3}
                    padAngle={0.02}
                  >
                    {#snippet aboveMarks()}
                      <Text
                        value={wholePercent(tirPercentage)}
                        textAnchor="middle"
                        verticalAnchor="middle"
                        dy={-8}
                        class="fill-foreground text-2xl font-bold"
                      />
                      <Text
                        value="In range"
                        textAnchor="middle"
                        verticalAnchor="middle"
                        dy={16}
                        class="fill-muted-foreground text-xs"
                      />
                    {/snippet}
                  </PieChart>
                </div>
                <ChartKey
                  class="pt-2"
                  items={rangeStats.map((stat) => ({ texture: stat.texture, label: stat.key }))}
                />
              {:else}
                <div class="flex h-[300px] items-center justify-center">
                  <EmptyState art="report-pages" size="compact" title="No data available" />
                </div>
              {/if}
            </div>
          </Card.Content>
        </Card.Root>

        <Card.Root>
          <Card.Header>
            <Card.Title class="text-lg">Distribution statistics</Card.Title>
          </Card.Header>
          <Card.Content>
            <div class="overflow-x-auto print:overflow-visible">
              <Table.Root>
                <Table.Header>
                  <Table.Row>
                    <Table.Head>Range</Table.Head>
                    <Table.Head class="text-right">Time (%)</Table.Head>
                  </Table.Row>
                </Table.Header>
                <Table.Body>
                  {#each rangeStats as stat (stat.key)}
                    <Table.Row>
                      <Table.Cell>
                        <div class="flex items-center gap-2">
                          <TextureSwatch texture={stat.texture} />
                          {stat.key}
                        </div>
                      </Table.Cell>
                      <Table.Cell class="text-right font-medium">
                        {onePlacePercent(stat.value)}
                      </Table.Cell>
                    </Table.Row>
                  {/each}
                </Table.Body>
              </Table.Root>
            </div>
          </Card.Content>
        </Card.Root>
      </div>

      <Card.Root>
        <Card.Header>
          <Card.Title class="text-lg">Hourly distribution</Card.Title>
          <Card.Description>
            Percentage of time in each glucose range by hour of day
          </Card.Description>
        </Card.Header>
        <Card.Content>
          <HourlyGlucoseDistributionChart
            averagedStats={report.averagedStats}
            thresholds={report.hourlyBandThresholds}
          />
        </Card.Content>
      </Card.Root>

      <div class="grid gap-6 @2xl:grid-cols-2 @4xl:grid-cols-3 print:grid-cols-3 print:gap-3">
        <Card.Root>
          <Card.Header>
            <Card.Title class="text-lg">
              {report.analysis?.gmi?.value != null ? "GMI" : a1cLabel(true)}
            </Card.Title>
            <Card.Description>Based on average glucose</Card.Description>
          </Card.Header>
          <Card.Content>
            <div class="mb-3 flex flex-wrap items-baseline justify-between gap-x-2">
              <span class="text-muted-foreground">
                {report.analysis?.gmi?.value != null ? "GMI (%)" : a1cLabel(true)}
              </span>
              <span class="text-lg font-semibold tabular-nums whitespace-nowrap">
                {report.analysis?.gmi?.value != null
                  ? formatGmi(report.analysis.gmi.value)
                  : formatA1c(report.analysis?.glycemicVariability?.estimatedA1cDisplay)}
              </span>
            </div>
            <ReliabilityBadge
              reliability={report.analysis?.reliability}
              timeZoneUnavailableReason={report.timeZoneUnavailableReason}
            />
          </Card.Content>
        </Card.Root>

        <Card.Root>
          <Card.Header>
            <Card.Title class="text-lg">Glycemic variability</Card.Title>
            <Card.Description>GVI and PGS metrics</Card.Description>
          </Card.Header>
          <Card.Content>
            <div class="divide-y divide-border">
              <div
                class="flex flex-wrap items-baseline justify-between gap-x-2 py-2 first:pt-0 last:pb-0"
              >
                <span class="text-muted-foreground">GVI</span>
                <span class="text-lg font-semibold tabular-nums whitespace-nowrap">
                  {overallStats.gvi != null ? overallStats.gvi.toFixed(2) : "No estimate"}
                </span>
              </div>
              <div
                class="flex flex-wrap items-baseline justify-between gap-x-2 py-2 first:pt-0 last:pb-0"
              >
                <span class="text-muted-foreground">PGS</span>
                <span class="text-lg font-semibold tabular-nums whitespace-nowrap">
                  {overallStats.pgs != null ? overallStats.pgs.toFixed(1) : "No estimate"}
                </span>
              </div>
            </div>
          </Card.Content>
        </Card.Root>

        <Card.Root>
          <Card.Header>
            <Card.Title class="text-lg">Fluctuation</Card.Title>
            <Card.Description>Daily glucose changes</Card.Description>
          </Card.Header>
          <Card.Content>
            <div class="divide-y divide-border">
              <div
                class="flex flex-wrap items-baseline justify-between gap-x-2 py-2 first:pt-0 last:pb-0"
              >
                <span class="text-muted-foreground">Mean total daily change</span>
                <span class="text-lg font-semibold tabular-nums whitespace-nowrap">
                  {overallStats.meanTotalDailyChange != null
                    ? `${bgText(overallStats.meanTotalDailyChange)} ${bgLabel()}`
                    : "No estimate"}
                </span>
              </div>
              <div
                class="flex flex-wrap items-baseline justify-between gap-x-2 py-2 first:pt-0 last:pb-0"
              >
                <span class="text-muted-foreground">Time in fluctuation</span>
                <span class="text-lg font-semibold tabular-nums whitespace-nowrap">
                  {overallStats.timeInFluctuation != null
                    ? onePlacePercent(overallStats.timeInFluctuation)
                    : "No estimate"}
                </span>
              </div>
            </div>
          </Card.Content>
        </Card.Root>
      </div>
    {/if}
  </div>
{/if}
