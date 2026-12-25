<script lang="ts">
  import type { ScheduleEntry } from "@nocturne/api-client";
  import { AreaChart } from "layerchart";
  import { curveStepAfter } from "d3";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  interface Props {
    /** A day in order from midnight, as the API sends it. */
    entries: ScheduleEntry[];
  }

  let { entries }: Props = $props();

  const HOURS_IN_DAY = 24;

  const chartData = $derived.by(() => {
    const steps = entries.map((entry) => ({
      hour: (entry.timeAsSeconds ?? 0) / 3600,
      rate: entry.value ?? 0,
    }));
    const last = steps.at(-1);
    // curveStepAfter draws a step only up to the point after it.
    return last ? [...steps, { ...last, hour: HOURS_IN_DAY }] : [];
  });

  function niceMax(val: number): number {
    if (val <= 0.5) return 0.5;
    if (val <= 1) return 1;
    if (val <= 1.5) return 1.5;
    if (val <= 2) return 2;
    if (val <= 2.5) return 2.5;
    if (val <= 3) return 3;
    return Math.ceil(val);
  }

  const yMax = $derived.by(() => {
    if (chartData.length === 0) return 1;
    const maxRate = Math.max(...chartData.map((d) => d.rate), 0.1);
    return niceMax(maxRate);
  });

  const hasData = $derived(chartData.length > 0);
</script>

{#if hasData}
  <ChartSummary text="Step chart of the scheduled basal rate across the day, in units per hour." />
  <AreaChart
    data={chartData}
    x="hour"
    series={[
      {
        key: "rate",
        color: "var(--insulin-scheduled-basal)",
      },
    ]}
    xDomain={[0, HOURS_IN_DAY]}
    yDomain={[0, yMax]}
    padding={{ top: 4, right: 20, bottom: 2, left: 20 }}
    props={{
      area: { curve: curveStepAfter, fillOpacity: 0.2 },
      xAxis: { format: () => "" },
    }}
  />
{:else}
  <div class="flex h-full items-center justify-center text-muted-foreground text-xs">
    No scheduled basal rate data
  </div>
{/if}
