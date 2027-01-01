<script lang="ts">
  // One surface that shows the current glucose, over a real realtime store, which it hands back.
  import type { Component } from "svelte";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";

  interface Props {
    surface: Component<Record<string, unknown>>;
    given?: Record<string, unknown>;
    onstore: (store: RealtimeStore) => void;
  }

  let { surface: Surface, given = {}, onstore }: Props = $props();

  // The store outlives a test, so a first read of the last test would still count.
  const store = createTestRealtimeStore();
  store.currentReadingLoaded = false;
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Sidebar.Provider>
  <div class="@container w-full"><Surface {...given} /></div>
</Sidebar.Provider>
