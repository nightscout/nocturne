<script lang="ts">
  import type { Snippet } from "svelte";
  import { SUMMARY } from "./classes.js";
  import { getInstallGuide } from "./guide.svelte.js";

  interface Props {
    /** What a person finds in it. */
    title: string;
    children: Snippet;
  }

  let { title, children }: Props = $props();

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

<!-- What a step does not need. The page of the guide shows all of it. -->
{#if guide?.inSetupGuide}
  <details class="mb-4">
    <summary class={SUMMARY}>{title}</summary>
    <div class="mt-3">{@render children()}</div>
  </details>
{:else}
  {@render children()}
{/if}
