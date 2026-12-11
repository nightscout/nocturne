<script lang="ts">
  // Test-only harness: the authenticated layout's shape in miniature. It creates the realtime store,
  // reads the current reading as the header does, and places server markup with {@html} as
  // GlucoseChartCard places the plot snapshot.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "./realtime-store.svelte";

  let { markup, onstore }: { markup: string; onstore: (store: RealtimeStore) => void } = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<p data-testid="current-bg">{store.currentBG}</p>
<!-- eslint-disable-next-line svelte/no-at-html-tags -- a test fixture, no user input -->
<div>{@html markup}</div>
