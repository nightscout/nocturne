<script lang="ts">
  // The chart card as Day in review mounts it: a past day by `dateRange`, which it reads itself.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import GlucoseChartCard from "./GlucoseChartCard.svelte";

  let { dateRange }: { dateRange: { from: Date; to: Date } } = $props();

  createTestRealtimeStore();
</script>

<div class="h-[600px] w-[800px]">
  <GlucoseChartCard {dateRange} showPredictions={false} externalPredictionData={null} />
</div>
