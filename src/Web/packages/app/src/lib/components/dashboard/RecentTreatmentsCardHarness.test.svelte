<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import type { ReadList, RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import type { Bolus } from "#lib/api/index.js";
  import RecentTreatmentsCard from "./RecentTreatmentsCard.svelte";

  interface Props {
    entries?: EntryRecord[];
    /** What the store holds. */
    boluses?: Bolus[];
    failed?: ReadList;
    /** How many minutes ago the gap of a failed read ended. */
    gapEndedMinutesAgo?: number;
    onstore?: (store: RealtimeStore) => void;
  }

  let { entries, boluses = [], failed, gapEndedMinutesAgo = 0, onstore }: Props = $props();

  // The card and the entry dialog read the store from context.
  const store = createTestRealtimeStore();
  (["boluses", "carbIntakes", "bgChecks", "notes", "deviceEvents"] as const).forEach((list) =>
    setListRead(store, list, list === failed ? "failed" : "loaded", {
      fromMs: 0,
      toMs: Date.now() - gapEndedMinutesAgo * 60_000,
    })
  );
  // svelte-ignore state_referenced_locally
  store.boluses = boluses;
  // svelte-ignore state_referenced_locally
  onstore?.(store);
</script>

<RecentTreatmentsCard {entries} />
