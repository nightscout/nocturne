<script lang="ts">
  import type { Snippet } from "svelte";
  import { SUMMARY } from "./classes.js";
  import { getInstallGuide } from "./guide.svelte.js";

  interface Props {
    children: Snippet;
  }

  let { children }: Props = $props();

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

<!-- What a step does not need. The page of the guide shows all of it. -->
{#if guide?.inSetupGuide}
  <details class="mb-4">
    <summary class={SUMMARY}>More about this</summary>
    <div class="mt-3">{@render children()}</div>
  </details>
{:else}
  {@render children()}
{/if}
