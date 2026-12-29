<script lang="ts">
  import { guide } from "./guide.svelte.js";
  import type { Chapter } from "./plan.js";
  import { chapterNeeds } from "./steps.svelte.js";

  interface Props {
    chapter: Chapter;
  }

  let { chapter }: Props = $props();

  const needs = $derived(chapterNeeds(chapter, guide.reading.selections.hosting));
</script>

{#if needs.length > 0}
  <h3 class="mt-5 text-sm font-medium">What you need</h3>
  <ul class="mt-1 list-disc space-y-1 pl-5 text-sm text-muted-foreground">
    {#each needs as need (need)}<li>{need}</li>{/each}
  </ul>
{/if}
