<script lang="ts">
  import type { Snippet } from "svelte";

  let {
    connectorId,
    historyHref,
    extras,
  }: {
    connectorId: string;
    historyHref?: string;
    extras?: Snippet<[{ connector: { id: string } }]>;
  } = $props();
</script>

{#if historyHref}<a href={historyHref}>history link</a>{/if}
{@render extras?.({ connector: { id: connectorId } })}
