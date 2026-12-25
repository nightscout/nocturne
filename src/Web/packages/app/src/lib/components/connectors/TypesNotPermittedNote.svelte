<script lang="ts">
  import { dataTypePhrase } from "#lib/utils/data-type-labels.svelte.js";

  interface Props {
    /** The record types the token of a connector has no right to read. */
    types: string[] | undefined;
    class?: string;
  }

  const { types = [], class: className = "" }: Props = $props();
</script>

{#each types as type (type)}
  <span class="block {className}">
    The token has no right to read {dataTypePhrase(type)}. Nocturne does not copy them.
  </span>
{/each}
