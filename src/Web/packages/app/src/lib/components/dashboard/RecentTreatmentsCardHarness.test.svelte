<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import type { ReadList } from "#lib/stores/realtime-store.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import RecentTreatmentsCard from "./RecentTreatmentsCard.svelte";

  let { entries, failed }: { entries?: EntryRecord[]; failed?: ReadList } = $props();

  // The card and the entry dialog read the store from context.
  const store = createTestRealtimeStore();
  (["boluses", "carbIntakes", "bgChecks", "notes", "deviceEvents"] as const).forEach((list) =>
    setListRead(store, list, list === failed ? "failed" : "loaded")
  );
</script>

<RecentTreatmentsCard {entries} />
