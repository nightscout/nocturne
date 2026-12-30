<script lang="ts">
  import type { Snippet } from "svelte";
  import { requireInstallGuide } from "./guide.svelte.js";

  interface Props {
    /** The id of a section of this guide. */
    to: string;
    children: Snippet;
  }

  let { to, children }: Props = $props();

  const guide = requireInstallGuide();
</script>

<!-- The part after # is a screen of the setup guide, so a link to a section leaves the screen. -->
{#if guide.inSetupGuide}
  {@render children()}
{:else}
  <a href="#{to}" class="text-primary hover:underline">{@render children()}</a>
{/if}
