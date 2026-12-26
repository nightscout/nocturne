<script lang="ts">
  // Mounts the real replay view with the dashboard's chart-data engine, which reads a realtime store.
  import type { ComponentProps } from "svelte";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReplayView from "./ReplayView.svelte";

  let {
    rules = [],
    ...rest
  }: Omit<ComponentProps<typeof ReplayView>, "rules" | "chartEngine"> & {
    rules?: ComponentProps<typeof ReplayView>["rules"];
  } = $props();

  createTestRealtimeStore();
</script>

<div class="w-[800px]">
  <ReplayView
    {...rest}
    {rules}
    chartEngine={({ range, onSettled }) =>
      createChartDataEngine({ dateRange: range, enablePredictions: false, onSettled })
    }
  />
</div>
