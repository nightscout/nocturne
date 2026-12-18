<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as alarmState from "#lib/stores/alarm-state.svelte.js";

  /**
   * The less urgent alarm that came while a more urgent one is up. Each urgent alarm's dialog shows
   * it, as content outside a modal dialog is inert.
   */
  const banner = $derived(alarmState.getBanner());
  const title = $derived(banner?.title || "Alarm");
</script>

{#if banner}
  <div
    role="status"
    class="relative mx-auto flex w-full max-w-lg items-center gap-3 rounded-md bg-background p-3 text-foreground shadow-lg"
  >
    <TriangleAlert class="h-5 w-5 shrink-0" />
    <p class="flex-1 text-sm">
      <span class="font-semibold">Other alarm:</span>
      {title}
    </p>
    <Button
      variant="secondary"
      size="sm"
      onclick={alarmState.dismissBanner}
      aria-label="Dismiss {title}"
    >
      Dismiss
    </Button>
  </div>
{/if}
