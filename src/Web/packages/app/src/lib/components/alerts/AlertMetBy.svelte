<script lang="ts">
  import type { AlertMetPoint } from "@nocturne/api-client";
  import { cn } from "#lib/utils/index.js";
  import { metPointText } from "./metByText.svelte";

  interface Props {
    /** What the conditions met when the alert started. */
    points: AlertMetPoint[] | null | undefined;
    class?: string;
  }

  let { points, class: className }: Props = $props();

  const lines = $derived((points ?? []).map(metPointText).filter((line) => line !== null));
</script>

{#if lines.length > 0}
  <ul class={cn("text-xs", className)} data-testid="alert-met-by">
    {#each lines as line, i (i)}
      <li>{line}</li>
    {/each}
  </ul>
{/if}
