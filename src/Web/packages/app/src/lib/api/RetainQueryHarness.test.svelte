<script lang="ts">
  import { retainQuery } from "./retain-query.svelte.js";

  let {
    getThing,
    id,
    wanted = true,
    shown = true,
    retain = false,
  }: {
    getThing: (id: string) => { current: string | undefined };
    id: string;
    wanted?: boolean;
    shown?: boolean;
    retain?: boolean;
  } = $props();

  const thing = $derived(wanted ? getThing(id) : null);
  // svelte-ignore state_referenced_locally
  if (retain) retainQuery(() => thing);
</script>

{#if shown}
  <output>{thing?.current ?? "none"}</output>
{/if}
