<script lang="ts">
  // Mounts the real replay view with the dashboard's chart-data engine, which reads a realtime store.
  import type { AlertReplayResult } from "@nocturne/api-client";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReplayView from "./ReplayView.svelte";

  let { result }: { result: AlertReplayResult } = $props();

  createTestRealtimeStore();
</script>

<div class="w-[800px]">
  <ReplayView
    {result}
    rules={[]}
    chartEngine={({ range, onSettled }) =>
      createChartDataEngine({ dateRange: range, enablePredictions: false, onSettled })
    }
  />
</div>
