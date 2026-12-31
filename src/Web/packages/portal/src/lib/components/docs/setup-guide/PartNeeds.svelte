<script lang="ts">
  import type { Needs } from "./steps.svelte.js";

  let { groups }: { groups: readonly Needs[] } = $props();
</script>

{#if groups.length > 0}
  <h3 class="mt-5 text-sm font-medium">What you need</h3>
  {#each groups as { of, needs }, index (index)}
    {#if of}<p class="mt-2 text-sm">For {of}:</p>{/if}
    <ul class="mt-1 list-disc space-y-1 pl-5 text-sm text-muted-foreground">
      {#each needs as need (need)}<li>{need}</li>{/each}
    </ul>
  {/each}
{/if}
