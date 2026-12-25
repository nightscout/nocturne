<script lang="ts">
  import { Button, type ButtonProps } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";

  /** Reads a link or code again after a read that brought no verdict on it. */
  let { query, ...rest }: { query: { refresh(): Promise<void> } | null | undefined } & ButtonProps =
    $props();

  let busy = $state(false);

  async function retry() {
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

<Button {...rest} onclick={retry} disabled={busy}>
  {#if busy}<Loader2 class="h-4 w-4 animate-spin" />{/if}
  Try again
</Button>
