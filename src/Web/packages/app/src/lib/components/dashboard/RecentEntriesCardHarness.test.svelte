<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import type { Entry } from "#lib/api/index.js";
  import RecentEntriesCard from "./RecentEntriesCard.svelte";

  let { entries, failed = false }: { entries?: Entry[]; failed?: boolean } = $props();

  // The card reads the store from context.
  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  setListRead(store, "glucose", failed ? "failed" : "loaded");
</script>

<RecentEntriesCard {entries} />
