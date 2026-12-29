<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { Button } from "#lib/components/ui/button/index.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    message: string;
    compact?: boolean;
    /** Reads again. A read that fails again leaves this note, so its rejection is not reported. */
    onRetry?: () => Promise<unknown> | undefined;
  }

  const { message, compact = false, onRetry }: Props = $props();

  let retrying = $state(false);

  async function retry() {
    retrying = true;
    try {
      await onRetry?.();
    } catch {
      // The reader still has its error, which this note is shown for.
    } finally {
      retrying = false;
    }
  }
</script>

<div
  role="status"
  class={cn(
    "flex flex-col items-center justify-center text-center text-destructive",
    compact ? "gap-1 px-4 py-3 text-xs" : "gap-2 px-6 py-10 text-sm"
  )}
>
  <TriangleAlert class={compact ? "size-5" : "size-8"} />
  <p>{message}</p>
  {#if onRetry}
    <Button variant="outline" size="sm" disabled={retrying} onclick={retry}>Try again</Button>
  {/if}
</div>
