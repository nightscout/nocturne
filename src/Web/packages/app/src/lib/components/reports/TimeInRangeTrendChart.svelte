<!--
  Time in each glucose range per day, week or month as a stacked bar, with the coefficient of
  variation as a line on its own right-hand axis. A bar with too few readings is faded, and the one
  that holds today is outlined.
-->
<script lang="ts">
  import { Axis, BarChart, Bars, Points, Spline, Tooltip } from "layerchart";
  import { scaleLinear } from "d3-scale";
  import { dashClass, patternClass, type TextureKey } from "@nocturne/charts/core";
  import type { TimeInRangeTrendBucket, TrendBucketSize } from "#lib/api/index.js";
  import ChartKey, { type ChartKeyItem } from "#lib/components/charts/print/ChartKey.svelte";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { bgLabel, bgText, onePlacePercent, wholePercent } from "#lib/utils/formatting.js";
  import { bucketAxisLabel, bucketName } from "./trend-bucket-names.svelte.js";

  interface Props {
    buckets: TimeInRangeTrendBucket[];
    bucketSize: TrendBucketSize;
  }

  let { buckets, bucketSize }: Props = $props();

  type BandKey = "veryLow" | "low" | "target" | "high" | "veryHigh";
  type Row = Record<BandKey, number> & { day: string; bucket: TimeInRangeTrendBucket };

  // Lowest glucose first, so a stack reads upward.
  const bands = $derived<{ key: BandKey; label: string; texture: TextureKey }[]>([
    { key: "veryLow", label: "Very low", texture: "very-low" },
    { key: "low", label: "Low", texture: "low" },
    { key: "target", label: "In range", texture: "in-range" },
    { key: "high", label: "High", texture: "high" },
    { key: "veryHigh", label: "Very high", texture: "very-high" },
  ]);
  const series = $derived(
    bands.map(({ key, label, texture }) => ({
      key,
      label,
      color: `var(--glucose-${texture})`,
      props: { class: patternClass(texture) },
    }))
  );

  const rows = $derived<Row[]>(
    buckets.map((bucket) => ({
      day: bucket.firstDay ?? "",
      bucket,
      veryLow: bucket.timeInRange?.veryLow ?? 0,
      low: bucket.timeInRange?.low ?? 0,
      target: bucket.timeInRange?.target ?? 0,
      high: bucket.timeInRange?.high ?? 0,
      veryHigh: bucket.timeInRange?.veryHigh ?? 0,
    }))
  );
  const lowCoverage = $derived(rows.filter((row) => row.bucket.isLowCoverage));
  const inProgress = $derived(
    rows.filter((row) => row.bucket.isInProgress && row.bucket.timeInRange)
  );

  const MAX_X_LABELS = 7;
  const xTicks = $derived.by(() => {
    const step = Math.ceil(rows.length / MAX_X_LABELS);
    return rows.filter((_, i) => i % step === 0).map((row) => row.day);
  });

  // The line is drawn on the percent scale of the bars, so the top of the variability axis lands on
  // 100%. The axis reaches at least 50%, or a steady 30% would fill the height of the chart.
  const variabilityTop = $derived(
    scaleLinear()
      .domain([0, Math.max(50, ...buckets.map((b) => b.coefficientOfVariation ?? 0))])
      .nice()
      .domain()[1]
  );
  const variabilityRows = $derived(rows.filter((row) => row.bucket.coefficientOfVariation != null));
  const onBarScale = (row: Row) =>
    ((row.bucket.coefficientOfVariation ?? 0) / variabilityTop) * 100;

  const keyItems = $derived<ChartKeyItem[]>([
    ...bands.map(({ label, texture }) => ({ label, texture })),
    { label: "Coefficient of variation (CV)", texture: "variability", shape: "line" },
  ]);
</script>

<ChartSummary
  text="Stacked bar chart of the time in each glucose range, with a line for the coefficient of variation. The table below gives the same figures."
/>
<div class="h-[300px] w-full @md:h-[380px] print:h-[320px]">
  <BarChart
    data={rows}
    x="day"
    {series}
    seriesLayout="stack"
    bandPadding={0.2}
    yDomain={[0, 100]}
    tooltipContext={{ mode: "band" }}
    padding={{ top: 8, right: 48, bottom: 28, left: 40 }}
    props={{
      xAxis: {
        ticks: xTicks,
        format: (day: string) => bucketAxisLabel(day, bucketSize),
        tickOcclusion: true,
      },
      yAxis: { format: (value: number) => wholePercent(value), ticks: [0, 20, 40, 60, 80, 100] },
      bars: { strokeWidth: 0 },
    }}
  >
    {#snippet aboveMarks({ context })}
      <Bars data={lowCoverage} x="day" y={() => [0, 100]} strokeWidth={0} class="fill-card/60" />
      <Bars
        data={inProgress}
        x="day"
        y={() => [0, 100]}
        fill="none"
        strokeWidth={2}
        class="stroke-foreground [stroke-dasharray:4_3]"
      />
      <Spline
        data={rows}
        x="day"
        y={onBarScale}
        defined={(row: Row) => row.bucket.coefficientOfVariation != null}
        class="fill-none stroke-foreground stroke-2 {dashClass('variability')}"
      />
      <Points
        data={variabilityRows}
        x="day"
        y={onBarScale}
        r={rows.length > 45 ? 1.5 : 3}
        class="fill-foreground stroke-card"
      />
      <Axis
        placement="right"
        scale={scaleLinear().domain([0, variabilityTop]).range(context.yScale.range())}
        format={(value: number) => wholePercent(value)}
        ticks={5}
        label="CV"
      />
    {/snippet}
    {#snippet tooltip({ context })}
      <Tooltip.Root {context}>
        {#snippet children({ data }: { data: Row })}
          {@const bucket = data.bucket}
          <Tooltip.Header value={bucketName(bucket, bucketSize)} />
          <Tooltip.List>
            {#if bucket.timeInRange}
              {#each series.toReversed() as band (band.key)}
                <Tooltip.Item
                  label={band.label}
                  value={onePlacePercent(data[band.key])}
                  color={band.color}
                  valueAlign="right"
                />
              {/each}
              {#if bucket.coefficientOfVariation != null}
                <Tooltip.Separator />
                <Tooltip.Item
                  label="CV"
                  value={onePlacePercent(bucket.coefficientOfVariation)}
                  color="var(--foreground)"
                  valueAlign="right"
                />
              {/if}
              {#if bucket.standardDeviation != null}
                <Tooltip.Item
                  label="SD"
                  value={`${bgText(bucket.standardDeviation)} ${bgLabel()}`}
                  valueAlign="right"
                />
              {/if}
              <Tooltip.Separator />
              <Tooltip.Item
                label="Time with readings"
                value={wholePercent(bucket.coveragePercent ?? 0)}
                valueAlign="right"
              />
            {:else}
              <Tooltip.Item label="Time with readings" value={wholePercent(0)} valueAlign="right" />
            {/if}
          </Tooltip.List>
          {#if bucket.isInProgress}
            <p class="mt-1 text-xs text-muted-foreground">Not finished: figures up to now</p>
          {/if}
        {/snippet}
      </Tooltip.Root>
    {/snippet}
  </BarChart>
</div>
<ChartKey class="mt-2" items={keyItems} />
<div class="mt-2 space-y-1 text-center text-xs text-muted-foreground">
  {#if lowCoverage.length > 0}
    <p>A faded bar has too few readings, so its figures can be less exact.</p>
  {/if}
  {#each inProgress as row (row.day)}
    <p>
      The bar with a dashed outline ({bucketName(row.bucket, bucketSize)}) is not finished. It shows
      the figures up to now.
    </p>
  {/each}
</div>
