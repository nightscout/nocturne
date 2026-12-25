<script lang="ts">
  // Mounts the real chart with a realtime store, which the chart-data engine reads.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReportGlucoseChart from "./ReportGlucoseChart.svelte";

  let {
    from,
    to,
    insulin,
    onSettled,
  }: { from: Date; to: Date; insulin: boolean; onSettled?: () => void } = $props();

  createTestRealtimeStore();
</script>

<div class="w-[600px]">
  <ReportGlucoseChart {from} {to} {insulin} {onSettled}>
    {#snippet under()}
      <rect data-testid="under" />
    {/snippet}
    {#snippet over()}
      <rect data-testid="over" />
    {/snippet}
  </ReportGlucoseChart>
</div>
