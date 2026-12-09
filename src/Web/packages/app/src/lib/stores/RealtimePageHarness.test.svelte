<script lang="ts">
  // Test-only harness: renders a page inside the realtime store's context. The store is a
  // singleton, so `onstore` resets whatever a test sets on it.
  import type { Component } from "svelte";
  import { createRealtimeStore } from "./realtime-store.svelte";
  import type { RealtimeStore } from "./realtime-store.svelte";

  let {
    Page,
    onstore,
  }: { Page: Component; onstore: (store: RealtimeStore) => void } = $props();

  const store = createRealtimeStore({
    url: "",
    reconnectAttempts: 0,
    reconnectDelay: 0,
    maxReconnectDelay: 0,
    pingTimeout: 0,
    pingInterval: 0,
  });
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Page />
