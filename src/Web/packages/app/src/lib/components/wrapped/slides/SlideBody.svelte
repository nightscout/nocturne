<!-- A slide's text and chart, stacked from the top of the stage. -->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { cn } from "#lib/utils/index.js";

  let { class: className, children }: { class?: string; children: Snippet } = $props();
</script>

<div class={cn("slide-body absolute inset-0 flex flex-col px-6 pt-5.5", className)}>
  {@render children()}
</div>

<style>
  /* A dawn sky is too light behind white text without a shade under it. */
  :global([data-sky="dawn"]) .slide-body {
    text-shadow:
      0 1px 14px rgb(7 12 32 / 0.75),
      0 0 2px rgb(7 12 32 / 0.6);
  }
</style>
