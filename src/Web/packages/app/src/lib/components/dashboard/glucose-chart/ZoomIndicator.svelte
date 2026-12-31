<script lang="ts">
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import { Button } from "#lib/components/ui/button/index.js";
  import { time } from "#lib/utils/formatting.js";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";

  interface Props {
    isZoomed: boolean;
    brushXDomain: [Date, Date] | null;
    onResetZoom: () => void;
    resetButton?: HTMLElement | null;
  }

  let { isZoomed, brushXDomain, onResetZoom, resetButton = $bindable(null) }: Props = $props();
  const zone = getRecordZone();
</script>

{#if isZoomed}
  <div
    class="flex items-center justify-between px-4 py-2 mb-2 bg-primary/5 border border-primary/20 rounded-lg print:hidden"
  >
    <div class="flex items-center gap-2 text-sm text-primary">
      <span class="font-medium">Zoomed view</span>
      {#if brushXDomain}
        <span class="text-xs text-muted-foreground">
          {time(brushXDomain[0], { timeZone: zone.current })} -
          {time(brushXDomain[1], {
            timeZone: zone.current,
          })}
        </span>
      {/if}
    </div>
    <Button bind:ref={resetButton} variant="link" size="xs" onclick={onResetZoom}>
      <RotateCcw size={12} />
      Reset zoom
    </Button>
  </div>
{/if}
