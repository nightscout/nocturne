<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import MealsWidget from "./MealsWidget.svelte";

  interface Props {
    failed?: boolean;
    refused?: boolean;
    grams?: number[];
    /** How many minutes ago the gap of a failed read ended; without it, the gap has no end. */
    gapEndedMinutesAgo?: number;
    onstore?: (store: RealtimeStore) => void;
  }

  let {
    failed = false,
    refused = false,
    grams = [],
    gapEndedMinutesAgo,
    onstore,
  }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  setListRead(store, "carbIntakes", refused ? "refused" : failed ? "failed" : "loaded", {
    fromMs: 0,
    toMs: gapEndedMinutesAgo === undefined ? Infinity : Date.now() - gapEndedMinutesAgo * 60_000,
  });
  // svelte-ignore state_referenced_locally
  onstore?.(store);
  // svelte-ignore state_referenced_locally
  store.carbIntakes = grams.map((carbs, i) => ({
    id: `carb-${i}`,
    mills: Date.now() - (i + 2) * 60_000,
    carbs,
  }));
</script>

<MealsWidget />
