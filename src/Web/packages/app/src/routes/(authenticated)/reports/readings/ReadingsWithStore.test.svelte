<!-- The Readings report beside the realtime store its real charts read from. -->
<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import ReadingsPage from "./+page.svelte";

  createTestRealtimeStore();
</script>

<ReadingsPage />
