<script lang="ts">
  import { getInstallGuide } from "./guide.svelte.js";

  interface Props {
    /** The page has a line of its own here, and not only its heading. */
    onPage?: boolean;
    class?: string;
  }

  let { onPage = true, class: className }: Props = $props();

  // A markdown page has no guide.
  const guide = getInstallGuide();
</script>

{#if guide?.inSetupGuide}
  <h2>What you need</h2>
{:else if onPage}
  <p class={className}>You need:</p>
{/if}
