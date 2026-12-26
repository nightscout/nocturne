<script lang="ts">
  import type { Snippet } from "svelte";

  let {
    connectorId,
    historyCardId,
    extras,
  }: {
    connectorId: string;
    historyCardId?: string | null;
    extras?: Snippet<[{ connector: { id: string; dataSourceId?: string } }]>;
  } = $props();
</script>

{#if historyCardId === null}
  history needs an owner
{:else if historyCardId}
  <a href="#{historyCardId}">history link</a>
{/if}
{@render extras?.({ connector: { id: connectorId, dataSourceId: `${connectorId}-connector` } })}
