<!--
  A slide's text and chart, stacked from the top of the stage. On a phone held sideways the chart
  (`.plot`, round with `data-square`) or a list (`data-aside`) stands beside the text.
-->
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
  /* A round chart leaves room for the words under it on a short phone. */
  @media (max-height: 600px) {
    .slide-body > :global(.plot[data-square]) {
      max-width: 40dvh;
    }
  }
  @media (max-height: 500px) and (min-aspect-ratio: 4 / 3) {
    .slide-body {
      padding-block: 4px 10px;
      justify-content: safe center;
      gap: 8px;
    }
    .slide-body:has(> :global(:is(.plot, [data-aside]:not(:empty)))) {
      padding-right: 51%;
    }
    .slide-body > :global(:is(.plot, [data-aside])) {
      position: absolute;
      inset: 34px 24px 36px 53%;
      width: auto;
      height: auto;
      margin: auto 0;
    }
    .slide-body > :global(.plot[data-square]) {
      height: calc(100% - 64px);
      max-width: none;
      aspect-ratio: 1;
      margin-inline: auto;
    }
    .slide-body > :global([data-aside]) {
      inset-block: 0 10px;
      height: fit-content;
    }
  }
</style>
