<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import MealsWidget from "./MealsWidget.svelte";

  let { failed = false, grams = [] }: { failed?: boolean; grams?: number[] } =
    $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  setListRead(store, "carbIntakes", failed ? "failed" : "loaded");
  // svelte-ignore state_referenced_locally
  store.carbIntakes = grams.map((carbs, i) => ({
    id: `carb-${i}`,
    mills: Date.now() - (i + 2) * 60_000,
    carbs,
  }));
</script>

<MealsWidget />
