<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";

  const {
    deferDrawing = false,
    showPredictions = false,
    dateRange,
    initialChartData,
    initialDataPending = false,
    readChartData,
    title,
  }: {
    deferDrawing?: boolean;
    showPredictions?: boolean;
    dateRange?: { from: Date | string; to: Date | string };
    initialChartData?: { glucoseData?: unknown[] } | null;
    initialDataPending?: boolean;
    readChartData?: (window: { startTime: number; endTime: number; intervalMinutes: number }) => {
      current: unknown;
    };
    title?: string;
  } = $props();

  let hours = $state(1);
  const read = $derived(
    readChartData?.({ startTime: 0, endTime: hours * 3_600_000, intervalMinutes: 5 })
  );
</script>

<div
  data-testid="glucose-chart"
  data-defer-drawing={deferDrawing}
  data-show-predictions={showPredictions}
  data-readings={initialChartData?.glucoseData?.length}
  data-pending={initialDataPending}
  data-from={dateRange?.from}
  data-to={dateRange?.to}
  data-title={title}
  data-initial={JSON.stringify(initialChartData)}
>
  glucose chart
  {#if read}
    <Button onclick={() => hours++}>Next window</Button>
    <output data-testid="chart-read">{read.current}</output>
  {/if}
</div>
