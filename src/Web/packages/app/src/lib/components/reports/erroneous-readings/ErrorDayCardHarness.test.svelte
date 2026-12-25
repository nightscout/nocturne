<script lang="ts">
  // Mounts the real card with a realtime store, which the chart-data engine reads.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { ComponentProps } from "svelte";
  import ErrorDayCard from "./ErrorDayCard.svelte";

  let rest: ComponentProps<typeof ErrorDayCard> = $props();

  createTestRealtimeStore();
</script>

<div class="w-[600px]">
  <ErrorDayCard {...rest} />
</div>
