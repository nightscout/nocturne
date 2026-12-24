<script lang="ts">
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import { storedValues } from "#lib/connectors/stored-values.js";

  let { record }: { record: Record<string, unknown> } = $props();

  let open = $state(false);
  const stored = $derived(open ? storedValues(record) : null);
</script>

<details bind:open>
  <DisclosureSummary>Stored values</DisclosureSummary>
  {#if stored}
    <pre class="mt-2 max-w-md overflow-x-auto rounded bg-muted p-2 text-xs">{stored.values}</pre>
    {#if stored.extra}
      <p class="mt-2 text-xs text-muted-foreground">Extra fields</p>
      <pre class="mt-1 max-w-md overflow-x-auto rounded bg-muted p-2 text-xs">{stored.extra}</pre>
    {/if}
  {/if}
</details>
