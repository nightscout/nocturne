<script lang="ts">
  // Mounts the real replay view with the dashboard's chart-data engine, which reads a realtime store.
  import type { ComponentProps } from "svelte";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReplayView from "./ReplayView.svelte";

  let {
    rules = [],
    editingTree,
    ...rest
  }: Omit<ComponentProps<typeof ReplayView>, "rules" | "chartEngine"> & {
    rules?: ComponentProps<typeof ReplayView>["rules"];
  } = $props();

  // The editor holds its tree as deep state.
  // svelte-ignore state_referenced_locally
  const editorTree = $state(editingTree);

  createTestRealtimeStore();
</script>

<div class="w-[800px]">
  <ReplayView
    {...rest}
    {rules}
    editingTree={editorTree}
    chartEngine={({ range, onSettled }) =>
      createChartDataEngine({ dateRange: range, enablePredictions: false, onSettled })
    }
  />
</div>
