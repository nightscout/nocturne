<script lang="ts">
  import type { Snippet } from "svelte";

  let {
    connectorId,
    extras,
  }: {
    connectorId: string;
    extras?: Snippet<[{ connector: { id: string } }]>;
  } = $props();
</script>

{@render extras?.({ connector: { id: connectorId } })}
