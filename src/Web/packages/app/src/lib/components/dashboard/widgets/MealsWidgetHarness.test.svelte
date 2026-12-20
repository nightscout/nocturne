<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import MealsWidget from "./MealsWidget.svelte";

  let { failed = false }: { failed?: boolean } = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  setListRead(store, "carbIntakes", failed ? "failed" : "loaded");
  store.carbIntakes = [];
</script>

<MealsWidget />
