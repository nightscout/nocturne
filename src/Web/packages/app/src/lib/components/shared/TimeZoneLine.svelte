<script lang="ts">
  /** Names the patient's zone to a viewer whose own clock differs from it, and is nothing else. */
  import { onMount } from "svelte";
  import { getLocalTimeZone } from "@internationalized/date";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { keepSameClock } from "#lib/utils/timezone.js";

  interface Props {
    /** The zone the times beside the line are in; the patient's as the page knows it when not given. */
    timeZone?: string;
  }

  let { timeZone }: Props = $props();

  // The server does not know the viewer's zone.
  let viewerZone = $state<string | null>(null);
  onMount(() => {
    viewerZone = getLocalTimeZone();
  });

  const zone = $derived(timeZone ?? reportTimeZone());
</script>

{#if viewerZone !== null && !keepSameClock(zone, viewerZone)}
  <p class="text-xs text-muted-foreground">Dates and times are in the {zone} time zone.</p>
{/if}
