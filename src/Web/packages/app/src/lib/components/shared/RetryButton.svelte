<script lang="ts">
  import { Button, type ButtonProps } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";

  /** Reads a query again after a read that failed. */
  let {
    query,
    busy = $bindable(false),
    ...rest
  }: {
    query: { refresh(): Promise<void> } | null | undefined;
    busy?: boolean;
  } & ButtonProps = $props();

  async function retry() {
    if (busy) return;
    busy = true;
    try {
      await query?.refresh();
    } catch {
      // The page shows the query's own error.
    } finally {
      busy = false;
    }
  }
</script>

<!-- Not disabled while it reads: a disabled button loses the focus, also when the read fails again. -->
<Button {...rest} onclick={retry} aria-disabled={busy}>
  {#if busy}<Loader2 class="h-4 w-4 animate-spin" />{/if}
  Try again
</Button>
