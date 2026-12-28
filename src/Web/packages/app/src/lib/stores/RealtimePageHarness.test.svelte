<script lang="ts">
  // Test-only harness: renders a page inside the realtime store's context. The store is a
  // singleton, so `onstore` resets whatever a test sets on it.
  import type { Component } from "svelte";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "./realtime-store.svelte";

  let {
    Page,
    onstore,
    pageData,
  }: { Page: Component<never>; onstore: (store: RealtimeStore) => void; pageData?: object } =
    $props();

  // `never` takes every page's props type; a page reads only the route data a test gives it.
  const Rendered = $derived(Page as Component<{ data?: object }>);

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Rendered data={pageData} />
