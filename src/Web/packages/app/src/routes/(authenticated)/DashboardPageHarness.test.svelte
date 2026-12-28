<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import Page from "./+page.svelte";

  const {
    data,
    withRealtimeStore = false,
    currentReadingLoaded = false,
    glucoseFailed = false,
  }: {
    data: ComponentProps<typeof Page>["data"];
    /** Provide the layout's realtime store, which never loads here and so is never ready. */
    withRealtimeStore?: boolean;
    /**
     * Mark the provided store's current reading as applied while the rest of its starting data is
     * not.
     */
    currentReadingLoaded?: boolean;
    /** Mark the provided store's first glucose read as failed. */
    glucoseFailed?: boolean;
  } = $props();

  // svelte-ignore state_referenced_locally
  if (withRealtimeStore) {
    const realtimeStore = createTestRealtimeStore();
    realtimeStore.currentReadingLoaded = currentReadingLoaded;
    setListRead(realtimeStore, "glucose", glucoseFailed ? "failed" : "loaded");
  }
</script>

<Page {data} />
