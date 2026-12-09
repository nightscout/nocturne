<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import RecentTreatmentsCard from "./RecentTreatmentsCard.svelte";

  let { entries }: { entries: EntryRecord[] } = $props();

  // The card and the entry dialog read the store from context. Never initialized, so no socket opens.
  createTestRealtimeStore();
</script>

<RecentTreatmentsCard {entries} />
