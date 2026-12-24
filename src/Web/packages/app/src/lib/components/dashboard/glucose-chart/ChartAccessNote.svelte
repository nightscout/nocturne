<!-- Names the rows of a chart that are empty because the viewer's access leaves them out. -->
<script lang="ts">
  import { NotAvailable } from "#lib/components/shared/index.js";
  import type { DataCategoryScope } from "#lib/components/members/data-categories.js";
  import { readScopeName } from "#lib/constants/scope-labels.svelte.js";

  interface Props {
    /** The categories the chart draws rows from. */
    draws: readonly DataCategoryScope[];
    /** The categories the server left out of the chart's data. */
    withheld: readonly string[];
  }

  const { draws, withheld }: Props = $props();

  const missing = $derived(draws.filter((scope) => withheld.includes(scope)));
</script>

{#if missing.length > 0}
  <NotAvailable parts={missing.map(readScopeName)} class="py-1" />
{/if}
