<script lang="ts">
  const {
    deferDrawing = false,
    showPredictions = false,
    dateRange,
    initialChartData,
    initialDataPending = false,
  }: {
    deferDrawing?: boolean;
    showPredictions?: boolean;
    dateRange?: { from: Date | string; to: Date | string };
    initialChartData?: { glucoseData: unknown[] } | null;
    initialDataPending?: boolean;
  } = $props();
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
</div>
