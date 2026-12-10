<script lang="ts">
  // Test-only harness: exercises createRealtimeStore inside a real component
  // lifecycle so setContext() is valid. Hands the created store back to the test.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "./realtime-store.svelte";

  let { onstore }: { onstore: (store: RealtimeStore) => void } = $props();

  onstore(createTestRealtimeStore());
</script>
