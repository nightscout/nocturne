<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import RetryButton from "./RetryButton.svelte";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    message: string;
    compact?: boolean;
    /** The read that failed. With it, the note offers to read again. */
    query?: { refresh(): Promise<void> } | null;
  }

  const { message, compact = false, query }: Props = $props();

  let reading = $state(false);
</script>

<div
  role="status"
  class={cn(
    "flex flex-col items-center justify-center text-center text-destructive",
    compact ? "gap-1 px-4 py-3 text-xs" : "gap-2 px-6 py-10 text-sm"
  )}
>
  <TriangleAlert class={compact ? "size-5" : "size-8"} />
  <!-- The text changes, so that a screen reader also says that a second read failed. -->
  <p>{reading ? "Loading..." : message}</p>
  {#if query}
    <RetryButton {query} bind:busy={reading} variant="outline" size="sm" />
  {/if}
</div>
