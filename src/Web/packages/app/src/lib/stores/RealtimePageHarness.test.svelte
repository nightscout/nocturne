<script lang="ts">
  // Test-only harness: renders a page inside the realtime store's context. The store is a
  // singleton, so `onstore` resets whatever a test sets on it.
  import type { Component } from "svelte";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "./realtime-store.svelte";

  let {
    Page,
    onstore,
  }: { Page: Component; onstore: (store: RealtimeStore) => void } = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Page />
