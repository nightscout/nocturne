<script lang="ts">
  import { AreaChart } from "layerchart";
  import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import type { AveragedStats, GlycemicThresholds } from "#lib/api/index.js";
  import ChartKey from "#lib/components/charts/print/ChartKey.svelte";
  import { hourlyBandSeries } from "./hourly-bands";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { bgLabel, typedPercent } from "#lib/utils/formatting.js";

  interface Props {
    averagedStats?: AveragedStats[];
    /** The band edges the API partitioned each hour on. */
    thresholds?: GlycemicThresholds;
  }

  interface HourlyRangeData {
    hour: number;
    veryLow: number;
    low: number;
    tightTarget: number;
    aboveTightTarget: number;
    high: number;
    veryHigh: number;
    count: number;
  }

  let { averagedStats, thresholds }: Props = $props();

  function transformToChartData(stats: AveragedStats[]): HourlyRangeData[] {
    return stats.map((s) => ({
      hour: s.hour ?? 0,
      veryLow: s.timeInRange?.veryLow ?? 0,
      low: s.timeInRange?.low ?? 0,
      tightTarget: s.timeInRange?.tightTarget ?? 0,
      aboveTightTarget: s.timeInRange?.aboveTightTarget ?? 0,
      high: s.timeInRange?.high ?? 0,
      veryHigh: s.timeInRange?.veryHigh ?? 0,
      count: s.count ?? 0,
    }));
  }

  // Format hour for display based on user's time format preference
  function formatHour(hour: number): string {
    if (timeFormat.current === "24") {
      return hour.toString().padStart(2, "0");
    }
    if (hour === 0) return "12AM";
    if (hour < 12) return `${hour}AM`;
    if (hour === 12) return "12PM";
    return `${hour - 12}PM`;
  }

  const chartSeries = $derived(hourlyBandSeries(thresholds));
  const rangeNames = $derived(
    chartSeries
      .map((s) => s.label)
      .filter(Boolean)
      .join(", ")
  );

  // Derived chart data
  const chartData = $derived(
    averagedStats && averagedStats.length > 0 ? transformToChartData(averagedStats) : []
  );
  const hasData = $derived(chartData?.some((d) => d.count > 0));
</script>

<div class="w-full">
  {#if hasData}
    <ChartSummary
      text={
        rangeNames
          ? `Stacked area chart of the share of readings in each glucose range for each hour of the day, as percentages. Ranges, in ${bgLabel()}: ${rangeNames}.`
          : "Stacked area chart of the share of readings in each glucose range for each hour of the day, as percentages."
      }
    />
    <div class="h-[350px] w-full">
      <AreaChart
        data={chartData}
        x="hour"
        yDomain={[0, 100]}
        series={chartSeries}
        seriesLayout="stack"
        props={{
          xAxis: {
            format: formatHour,
            tickOcclusion: true,
          },
          yAxis: {
            label: "Percentage",
            format: (v: number) => typedPercent(v),
          },
        }}
        padding={{ top: 20, right: 20, bottom: 40, left: 50 }}
      />
    </div>
    <ChartKey
      class="pt-2"
      items={chartSeries.map((s) => ({ texture: s.texture, label: s.label }))}
    />
  {:else}
    <div class="flex h-[350px] w-full items-center justify-center">
      <EmptyState
        art="report-pages"
        size="compact"
        title="No glucose data available"
        body="Hourly distribution requires glucose entries"
      />
    </div>
  {/if}
</div>
