<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import FiringChart from "./FiringChart.svelte";

  let rest: ComponentProps<typeof FiringChart> = $props();

  createTestRealtimeStore();
</script>

<FiringChart {...rest} />
