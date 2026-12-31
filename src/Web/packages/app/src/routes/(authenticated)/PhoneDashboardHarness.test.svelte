<!--
  The dashboard page in the real layout, with its sidebar and its chrome, and with the realtime store
  in the test's hands.
-->
<script lang="ts">
  import type { ComponentProps } from "svelte";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import Layout from "./+layout.svelte";
  import Page from "./+page.svelte";

  interface Props {
    layoutData: ComponentProps<typeof Layout>["data"];
    data: ComponentProps<typeof Page>["data"];
    onstore: (store: RealtimeStore) => void;
  }

  const { layoutData, data, onstore }: Props = $props();

  // The layout takes the store that is there. It is never started, so no socket opens.
  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Layout data={layoutData}>
  <Page {data} />
</Layout>
