<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import Page from "./+page.svelte";

  const {
    data,
    currentReadingLoaded = false,
    glucoseFailed = false,
  }: {
    data: ComponentProps<typeof Page>["data"];
    /** The store's current reading is applied, while the rest of its starting data is not. */
    currentReadingLoaded?: boolean;
    /** The store's first glucose read failed. */
    glucoseFailed?: boolean;
  } = $props();

  // svelte-ignore state_referenced_locally
  const realtimeStore = createTestRealtimeStore();
  realtimeStore.readsLiveData = () => data.canViewRealtimeData;
  // svelte-ignore state_referenced_locally
  realtimeStore.currentReadingLoaded = currentReadingLoaded;
  // svelte-ignore state_referenced_locally
  setListRead(realtimeStore, "glucose", glucoseFailed ? "failed" : "loaded");
</script>

<Page {data} />
