<script lang="ts">
  import { AreaChart } from "layerchart";
  import { patternClass } from "@nocturne/charts/core";
  import ChartKey from "#lib/components/charts/print/ChartKey.svelte";
  import { BASAL_BANDS } from "@nocturne/charts/core";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { EmptyState } from "#lib/components/shared/index.js";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  // Local type definition for hourly basal percentile data
  interface HourlyBasalPercentileData {
    hour?: number;
    p10?: number;
    p25?: number;
    median?: number;
    p75?: number;
    p90?: number;
    count?: number;
  }

  interface Props {
    data: HourlyBasalPercentileData[];
    loading?: boolean;
  }

  let { data, loading = false }: Props = $props();

  // Map backend data to chart format
  const chartData = $derived(data ?? []);

  const maxRate = $derived.by(() => {
    if (chartData.length === 0) return 3;
    const allRates = chartData
      .flatMap((d) => [d.p90, d.median])
      .filter((v): v is number => v !== undefined);
    return Math.max(3, Math.ceil(Math.max(...allRates) * 1.2));
  });

  // Format hour for display
  function formatHour(hour: number): string {
    if (hour === 0) return "12 AM";
    if (hour < 12) return `${hour} AM`;
    if (hour === 12) return "12 PM";
    return `${hour - 12} PM`;
  }

  const outer = { color: BASAL_BANDS.outer, props: { class: patternClass("percentile-outer") } };
  const inner = { color: BASAL_BANDS.inner, props: { class: patternClass("percentile-inner") } };
  const medianColor = BASAL_BANDS.median;
</script>

<div class="w-full">
  {#if loading}
    <div class="flex h-[400px] w-full items-center justify-center text-muted-foreground">
      <div class="text-center">
        <Loader2 class="mx-auto h-10 w-10 animate-spin opacity-50" />
        <p class="mt-2 font-medium">Loading basal data...</p>
      </div>
    </div>
  {:else if chartData.length > 0 && chartData.some((d) => (d.count ?? 0) > 0)}
    <ChartSummary
      text="Area chart of the basal rate for each hour of the day, in units per hour: the median, with bands for the 10th to 90th percentiles."
    />
    <div class="h-[400px] w-full">
      <AreaChart
        data={chartData}
        x={(d) => d.hour}
        y={(d) => d.median}
        series={[
          {
            key: "p10",
            value: [
              (d: HourlyBasalPercentileData) => d.p25,
              (d: HourlyBasalPercentileData) => d.p10,
            ],
            ...outer,
            label: "P10-P25",
          },
          {
            key: "p25",
            value: [
              (d: HourlyBasalPercentileData) => d.median,
              (d: HourlyBasalPercentileData) => d.p25,
            ],
            ...inner,
            label: "P25-Median",
          },
          {
            key: "median",
            value: [
              (d: HourlyBasalPercentileData) => d.median,
              (d: HourlyBasalPercentileData) => d.median,
            ],
            color: medianColor,
            props: {
              line: { strokeWidth: 2 },
            },
            label: "Median",
          },
          {
            key: "p75",
            value: [
              (d: HourlyBasalPercentileData) => d.median,
              (d: HourlyBasalPercentileData) => d.p75,
            ],
            ...inner,
            label: "Median-P75",
          },
          {
            key: "p90",
            value: [
              (d: HourlyBasalPercentileData) => d.p75,
              (d: HourlyBasalPercentileData) => d.p90,
            ],
            ...outer,
            label: "P75-P90",
          },
        ]}
        xDomain={[0, 23]}
        yDomain={[0, maxRate]}
        seriesLayout="overlap"
        tooltipContext={{ mode: "bisect-x" }}
        props={{
          xAxis: {
            tickMultiline: true,
            format: formatHour,
            tickOcclusion: true,
          },
          yAxis: {
            label: "Basal rate (U/hr)",
          },
        }}
        padding={{ top: 20, right: 20, bottom: 40, left: 50 }}
      />
    </div>

    <ChartKey
      class="mt-4"
      items={[
        {
          texture: "percentile-outer",
          label: "10th–25th / 75th–90th percentile",
          color: outer.color,
        },
        { texture: "percentile-inner", label: "25th–75th percentile", color: inner.color },
        {
          texture: "percentile-median",
          label: "Median basal rate",
          shape: "line",
          color: medianColor,
        },
      ]}
    />
  {:else}
    <div class="flex h-[400px] w-full items-center justify-center">
      <EmptyState
        art="report-pages"
        size="compact"
        title="No basal data available"
        body="No temp basal or basal treatments found in this period"
      />
    </div>
  {/if}
</div>
