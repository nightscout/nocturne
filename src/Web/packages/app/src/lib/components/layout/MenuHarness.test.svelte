<script lang="ts">
  // The header of a phone beside a sidebar, as the app layout has them.
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import MobileHeader from "./MobileHeader.svelte";

  createTestRealtimeStore();
</script>

<Sidebar.Provider>
  <Sidebar.Root><nav aria-label="Pages">Reports</nav></Sidebar.Root>
  <MobileHeader />
</Sidebar.Provider>
