<script lang="ts">
  import type { SensorRangeShare } from "#lib/api/index.js";
  import { onePlacePercent } from "#lib/utils/formatting.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    /** How much of the time the sensor showed LOW or HIGH, as the API gives it with the figures. */
    share: SensorRangeShare | null | undefined;
    /** The share is one of the readings, not of the time. */
    ofReadings?: boolean;
    class?: string;
  }

  let { share, ofReadings = false, class: className }: Props = $props();

  const below = $derived(share?.belowPercent ?? 0);
  const above = $derived(share?.abovePercent ?? 0);

  /** A share that is not zero is never written as zero. */
  const shareText = (percent: number) =>
    percent < 0.1 ? `<${onePlacePercent(0.1)}` : onePlacePercent(percent);
</script>

{#if below > 0 || above > 0}
  <p class={cn("m-0 text-xs text-muted-foreground", className)} data-testid="sensor-range-note">
    {#if ofReadings}
      {#if below > 0 && above > 0}
        The sensor showed LOW for {shareText(below)} and HIGH for {shareText(above)} of the
        readings.
      {:else if below > 0}
        The sensor showed LOW for {shareText(below)} of the readings.
      {:else}
        The sensor showed HIGH for {shareText(above)} of the readings.
      {/if}
    {:else if below > 0 && above > 0}
      The sensor showed LOW for {shareText(below)} and HIGH for {shareText(above)} of the time.
    {:else if below > 0}
      The sensor showed LOW for {shareText(below)} of the time.
    {:else}
      The sensor showed HIGH for {shareText(above)} of the time.
    {/if}
    Figures from these readings, such as the average, are estimates.
  </p>
{/if}
