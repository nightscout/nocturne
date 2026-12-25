<script lang="ts">
  // The sidebar's glucose widget over a real realtime store, which it hands back to the test.
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { Entry } from "#lib/websocket/types.js";
  import SidebarGlucoseWidget from "./SidebarGlucoseWidget.svelte";

  let { entries, onstore }: { entries: Entry[]; onstore: (store: RealtimeStore) => void } =
    $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  store.entries = entries;
  store.currentReadingLoaded = true;
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<div class="w-60"><SidebarGlucoseWidget /></div>
