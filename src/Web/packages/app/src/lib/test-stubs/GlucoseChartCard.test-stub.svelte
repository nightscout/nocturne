<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";

  const {
    deferDrawing = false,
    showPredictions = false,
    dateRange,
    initialChartData,
    initialDataPending = false,
    readChartData,
  }: {
    deferDrawing?: boolean;
    showPredictions?: boolean;
    dateRange?: { from: Date | string; to: Date | string };
    initialChartData?: { glucoseData: unknown[] } | null;
    initialDataPending?: boolean;
    readChartData?: (window: {
      startTime: number;
      endTime: number;
      intervalMinutes: number;
    }) => Promise<unknown>;
  } = $props();

  const HOUR_MS = 3_600_000;
  let hour = $state(0);
  let read = $state("");
  async function readHour(at: number) {
    hour = at;
    const window = { startTime: 0, endTime: at * HOUR_MS, intervalMinutes: 5 };
    read = JSON.stringify(await readChartData?.(window));
  }
</script>

<div
  data-testid="glucose-chart"
  data-defer-drawing={deferDrawing}
  data-show-predictions={showPredictions}
  data-readings={initialChartData?.glucoseData.length}
  data-pending={initialDataPending}
  data-from={dateRange?.from}
  data-to={dateRange?.to}
>
  glucose chart
  {#if readChartData}
    <Button onclick={() => readHour(hour + 1)}>Next window</Button>
    <Button onclick={() => readHour(hour - 1)}>Previous window</Button>
    <output data-testid="chart-read">{read}</output>
  {/if}
</div>
