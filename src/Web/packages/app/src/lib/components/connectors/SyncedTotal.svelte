<!--
  @component
  How many items a sync saved, of every kind of data. Those of a save that failed are not counted.
-->
<script lang="ts">
  import type { SyncResult } from "@nocturne/api-client";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    items: SyncResult["itemsSynced"];
    class?: string;
  }

  const { items, class: className }: Props = $props();
</script>

{#if items}
  <p class={className}>
    {plural(
      Object.values(items).reduce<number>((a, b) => a + (b ?? 0), 0),
      ["# item synced", "# items synced"]
    )}
  </p>
{/if}
