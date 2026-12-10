<script lang="ts">
  // Mounts a real chart component so the props-to-engine wiring under test is the
  // production one. A harness that built the engine itself would pass whether or
  // not the component keeps its `dateRange` prop reactive.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import GlucoseChart from "./GlucoseChart.svelte";
  import GlucoseChartCard from "./GlucoseChartCard.svelte";

  interface Props {
    component: "chart" | "card";
    initialRange: { from: Date; to: Date };
    /** Hands the test the setter for the range the chart is mounted with. */
    onready: (setRange: (range: { from: Date; to: Date }) => void) => void;
  }

  let { component, initialRange, onready }: Props = $props();

  createTestRealtimeStore();

  // svelte-ignore state_referenced_locally
  let dateRange = $state(initialRange);
  // svelte-ignore state_referenced_locally
  onready((range) => (dateRange = range));
</script>

<div class="h-[400px] w-[600px]">
  {#if component === "card"}
    <GlucoseChartCard {dateRange} showPredictions={false} />
  {:else}
    <GlucoseChart
      {dateRange}
      enablePredictions={false}
      enableInspection={false}
    />
  {/if}
</div>
