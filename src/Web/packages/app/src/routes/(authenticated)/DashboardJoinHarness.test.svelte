<!--
  The dashboard page with its real widgets and chart, beside a sidebar of a given width, with the
  realtime store in the test's hands.
-->
<script lang="ts">
  import type { ComponentProps } from "svelte";
  import "@nocturne/coach/theme.css";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import Page from "./+page.svelte";

  interface Props {
    data: ComponentProps<typeof Page>["data"];
    sidebar?: number;
    onstore: (store: RealtimeStore) => void;
  }

  const { data, sidebar = 256, onstore }: Props = $props();

  const store = createTestRealtimeStore();
  store.readsLiveData = () => data.canViewRealtimeData;
  // svelte-ignore state_referenced_locally
  onstore(store);
</script>

<Tooltip.Provider>
  <div class="flex bg-background text-foreground">
    <div class="w-(--sidebar) shrink-0 max-md:hidden" style:--sidebar="{sidebar}px"></div>
    <main class="@container/main min-w-0 flex-1 overflow-x-clip">
      <Page {data} />
    </main>
  </div>
</Tooltip.Provider>
