<script lang="ts">
  // Mounts the real chart with a realtime store, which the chart-data engine reads.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReportGlucoseChart from "./ReportGlucoseChart.svelte";

  let { from, to, insulin }: { from: Date; to: Date; insulin: boolean } = $props();

  createTestRealtimeStore();
</script>

<div class="w-[600px]">
  <ReportGlucoseChart {from} {to} {insulin}>
    {#snippet under()}
      <rect data-testid="under" />
    {/snippet}
    {#snippet over()}
      <rect data-testid="over" />
    {/snippet}
  </ReportGlucoseChart>
</div>
