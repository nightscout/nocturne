<script lang="ts">
  // Test-only harness: the engine reads the realtime store out of context and
  // registers effects, both of which need a real component lifecycle. Hands the
  // engine back to the test.
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { Entry } from "#lib/websocket/types.js";
  import { createChartDataEngine } from "./chart-data-engine.svelte";
  import type { ChartDataView } from "@nocturne/charts";
  import type { ChartDataEngineOptions } from "./chart-data-engine.svelte";

  interface Props {
    entries: Entry[];
    options: ChartDataEngineOptions;
    onengine: (engine: ChartDataView) => void;
    onstore?: (store: RealtimeStore) => void;
  }

  let { entries, options, onengine, onstore }: Props = $props();

  const store = createTestRealtimeStore();
  // Read once, deliberately: each test mounts the harness with the props it wants
  // and never changes them, so there is nothing for a closure to track.
  // svelte-ignore state_referenced_locally
  store.entries = entries;

  // svelte-ignore state_referenced_locally
  onstore?.(store);

  // svelte-ignore state_referenced_locally
  // Reads through the prop on every access, so a re-render with new options reaches the
  // engine the way a page data prop does.
  onengine(
    createChartDataEngine(
      new Proxy({} as ChartDataEngineOptions, {
        get: (_, key) => options[key as keyof ChartDataEngineOptions],
      })
    )
  );
</script>
