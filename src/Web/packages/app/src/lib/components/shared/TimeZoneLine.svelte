<script lang="ts">
  /**
   * Names the zone a page's times are in, the patient's unless the page set another, to a viewer
   * whose own clock differs from it, and is nothing else.
   */
  import { onMount } from "svelte";
  import { getLocalTimeZone } from "@internationalized/date";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { keepSameClock } from "#lib/utils/timezone.js";

  // The server does not know the viewer's zone.
  let viewerZone = $state<string | null>(null);
  onMount(() => {
    viewerZone = getLocalTimeZone();
  });

  const recordZone = getRecordZone();
  const zone = $derived(recordZone.current ?? reportTimeZone());
</script>

{#if viewerZone !== null && !keepSameClock(zone, viewerZone)}
  <p class="text-xs text-muted-foreground">Dates and times are in the {zone} time zone.</p>
{/if}
