<script lang="ts">
  import { tick } from "svelte";
  import { useSearchParams } from "runed/kit";
  import { z } from "zod";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { TrendBucketSize, TrendPeriod } from "#lib/api/index.js";
  import { getTimeInRangeTrend } from "#lib/api/generated/statistics.generated.remote.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { reportInstants } from "#lib/reports/report-day.js";
  import { visibleReportCategories } from "#lib/navigation/report-navigation.svelte.js";
  import {
    setReportPrintMeta,
    setReportPrintPreparation,
  } from "#lib/components/reports/print/report-print.svelte.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import ExcludedTimeNotice from "#lib/components/reports/ExcludedTimeNotice.svelte";
  import NoTimeZone from "#lib/components/reports/NoTimeZone.svelte";
  import TimeInRangeTrendChart from "#lib/components/reports/TimeInRangeTrendChart.svelte";
  import { bucketName } from "#lib/components/reports/trend-bucket-names.svelte.js";
  import { resolveTrendChoice, tooLongForDays } from "#lib/reports/trend-choice.js";
  import {
    bgLabel,
    bgRange,
    bgText,
    onePlacePercent,
    wholePercent,
  } from "#lib/utils/formatting.js";

  const urlParams = useSearchParams(
    z.object({
      period: z.string().nullable().default(null),
      by: z.string().nullable().default(null),
    }),
    { noScroll: true }
  );
  const choice = $derived(resolveTrendChoice(urlParams.period, urlParams.by));

  function choose(period: TrendPeriod, bucketSize: TrendBucketSize) {
    const next = resolveTrendChoice(period, bucketSize);
    urlParams.update({ period: next.period, by: next.bucketSize });
  }

  const periods = $derived([
    { value: TrendPeriod.SixWeeks, label: "6 weeks" },
    { value: TrendPeriod.ThreeMonths, label: "3 months" },
    { value: TrendPeriod.SixMonths, label: "6 months" },
    { value: TrendPeriod.TwelveMonths, label: "12 months" },
  ]);
  const bucketSizes = $derived([
    { value: TrendBucketSize.Day, label: "Day" },
    { value: TrendBucketSize.Week, label: "Week" },
    { value: TrendBucketSize.Month, label: "Month" },
  ]);

  const read = documentAnswers().over("getTimeInRangeTrend", getTimeInRangeTrend);
  const query = $derived(read(choice));
  const trendResource = contextResource(() => query, { errorTitle: "Error loading trends" });
  const trend = $derived(trendResource.current);
  const buckets = $derived(trend?.buckets ?? []);
  // Not the chosen size: the bars of the last choice stay on the page until the next ones arrive.
  const bucketSize = $derived(trend?.bucketSize ?? TrendBucketSize.Week);
  const withReadings = $derived(buckets.filter((bucket) => bucket.timeInRange));

  const days = $derived(trend?.from && trend.to ? { from: trend.from, to: trend.to } : null);
  setReportPrintMeta(() => (days ? { period: days } : {}));

  let excludedTime = $state<ExcludedTimeNotice>();
  setReportPrintPreparation(async () => {
    if (!query.current) await query.refresh();
    await tick();
    await excludedTime?.settle();
  });

  const canOpenYearOverview = $derived(
    visibleReportCategories({
      grantedScopes: page.data.effectivePermissions ?? [],
      anonymous: !page.data.user,
    }).some((c) => c.reports.some((r) => r.href === "/reports/year-overview"))
  );
</script>

<div class="@container space-y-6">
  <ExcludedTimeNotice bind:this={excludedTime} periods={days ? [reportInstants(days)] : []} />

  <div class="space-y-2 print:hidden">
    <div class="flex flex-wrap items-end gap-x-6 gap-y-3">
      <div class="space-y-1">
        <p id="trend-period-label" class="text-xs font-medium text-muted-foreground">Period</p>
        <ToggleGroup.Root
          type="single"
          variant="segmented"
          size="sm"
          value={choice.period}
          onValueChange={(value) => {
            const next = enumValue(TrendPeriod, value);
            if (next) choose(next, choice.bucketSize);
          }}
          aria-labelledby="trend-period-label"
        >
          {#each periods as period (period.value)}
            <ToggleGroup.Item value={period.value}>{period.label}</ToggleGroup.Item>
          {/each}
        </ToggleGroup.Root>
      </div>
      <div class="space-y-1">
        <p id="trend-bucket-label" class="text-xs font-medium text-muted-foreground">
          One bar for each
        </p>
        <ToggleGroup.Root
          type="single"
          variant="segmented"
          size="sm"
          value={choice.bucketSize}
          onValueChange={(value) => {
            const next = enumValue(TrendBucketSize, value);
            if (next) choose(choice.period, next);
          }}
          aria-labelledby="trend-bucket-label"
          aria-describedby={tooLongForDays(choice.period) ? "trend-no-days" : undefined}
        >
          {#each bucketSizes as size (size.value)}
            <ToggleGroup.Item
              value={size.value}
              disabled={size.value === TrendBucketSize.Day && tooLongForDays(choice.period)}
            >
              {size.label}
            </ToggleGroup.Item>
          {/each}
        </ToggleGroup.Root>
      </div>
    </div>
    {#if tooLongForDays(choice.period)}
      <p id="trend-no-days" class="text-xs text-muted-foreground">
        Daily bars are available for 6 weeks and 3 months.
        {#if canOpenYearOverview}
          To see each day of a year, open
          <a class="underline" href={resolve("/(authenticated)/reports/year-overview")}>
            Year overview
          </a>.
        {/if}
      </p>
    {/if}
  </div>

  {#if trend?.timeZoneUnavailableReason}
    <NoTimeZone reason={trend.timeZoneUnavailableReason}>
      Days, weeks and months start at midnight in your time zone.
    </NoTimeZone>
  {:else if trend && withReadings.length === 0}
    <EmptyState art="report-pages" title="No glucose readings in this period" />
  {:else if trend}
    <Card.Root>
      <Card.Content class="space-y-2 p-4 @md:p-6">
        <TimeInRangeTrendChart {buckets} {bucketSize} />
        <p class="text-center text-xs text-muted-foreground">
          In range is
          {bgRange(trend.thresholds?.targetBottom ?? 0, trend.thresholds?.targetTop ?? 0)}.
        </p>
      </Card.Content>
    </Card.Root>

    <div class="tabular-nums">
      <Table.Root>
        <Table.Header>
          <Table.Row>
            <Table.Head>Period</Table.Head>
            <Table.Head class="text-right">Below range</Table.Head>
            <Table.Head class="text-right">In range</Table.Head>
            <Table.Head class="text-right">Above range</Table.Head>
            <Table.Head class="text-right">CV</Table.Head>
            <Table.Head class="text-right">SD ({bgLabel()})</Table.Head>
            <Table.Head class="text-right">Time with readings</Table.Head>
          </Table.Row>
        </Table.Header>
        <Table.Body>
          {#each buckets.toReversed() as bucket (bucket.firstDay)}
            {@const range = bucket.timeInRange}
            <Table.Row>
              <Table.Cell>
                {bucketName(bucket, bucketSize)}
                {#if bucket.isInProgress}
                  <span class="text-muted-foreground">(not finished)</span>
                {/if}
              </Table.Cell>
              <Table.Cell class="text-right">
                {range ? onePlacePercent(range.belowRange ?? 0) : "–"}
              </Table.Cell>
              <Table.Cell class="text-right font-medium">
                {range ? onePlacePercent(range.target ?? 0) : "–"}
              </Table.Cell>
              <Table.Cell class="text-right">
                {range ? onePlacePercent(range.aboveRange ?? 0) : "–"}
              </Table.Cell>
              <Table.Cell class="text-right">
                {bucket.coefficientOfVariation != null
                  ? onePlacePercent(bucket.coefficientOfVariation)
                  : "–"}
              </Table.Cell>
              <Table.Cell class="text-right">
                {bucket.standardDeviation != null ? bgText(bucket.standardDeviation) : "–"}
              </Table.Cell>
              <Table.Cell class="text-right">
                {wholePercent(bucket.coveragePercent ?? 0)}
              </Table.Cell>
            </Table.Row>
          {/each}
        </Table.Body>
      </Table.Root>
    </div>
  {/if}
</div>
