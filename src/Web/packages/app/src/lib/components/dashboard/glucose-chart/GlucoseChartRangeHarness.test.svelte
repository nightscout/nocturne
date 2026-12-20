<script lang="ts">
  // Mounts the real card so the props-to-engine wiring under test is the production one. A
  // harness that built the engine itself would pass whether or not the card keeps its `dateRange`
  // prop reactive.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import GlucoseChartCard from "./GlucoseChartCard.svelte";

  interface Props {
    initialRange: { from: Date; to: Date };
    /** Hands the test the setter for the range the chart is mounted with. */
    onready: (setRange: (range: { from: Date; to: Date }) => void) => void;
  }

  let { initialRange, onready }: Props = $props();

  createTestRealtimeStore();

  // svelte-ignore state_referenced_locally
  let dateRange = $state(initialRange);
  // svelte-ignore state_referenced_locally
  onready((range) => (dateRange = range));
</script>

<div class="h-[400px] w-[600px]">
  <GlucoseChartCard {dateRange} showPredictions={false} />
</div>
