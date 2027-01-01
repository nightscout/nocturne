<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import type { Entry } from "#lib/api/index.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import RecentEntriesCard from "./RecentEntriesCard.svelte";

  interface Props {
    entries?: Entry[];
    /** What the store holds. */
    held?: Entry[];
    failed?: boolean;
    refused?: boolean;
    /** How many minutes ago the gap of a failed read ended; without it, the gap has no end. */
    gapEndedMinutesAgo?: number;
    onstore?: (store: RealtimeStore) => void;
  }

  let {
    entries,
    held = [],
    failed = false,
    refused = false,
    gapEndedMinutesAgo,
    onstore,
  }: Props = $props();

  // The card reads the store from context.
  const store = createTestRealtimeStore();
  store.readsLiveData = () => true;
  store.currentReadingLoaded = true;
  // svelte-ignore state_referenced_locally
  setListRead(store, "glucose", refused ? "refused" : failed ? "failed" : "loaded", {
    fromMs: 0,
    toMs: gapEndedMinutesAgo === undefined ? Infinity : Date.now() - gapEndedMinutesAgo * 60_000,
  });
  // svelte-ignore state_referenced_locally
  store.entries = held;
  // svelte-ignore state_referenced_locally
  onstore?.(store);
</script>

<RecentEntriesCard {entries} />
