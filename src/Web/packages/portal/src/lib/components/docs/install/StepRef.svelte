<script lang="ts">
  import { getInstallGuide } from "./guide.svelte.js";
  import { SHARED_GUIDE_IDS } from "./guide-ids.js";
  import { installSections } from "./install-guides.svelte.js";

  interface Props {
    /** The id of a step of this guide. */
    to: string;
    /** Its number on the page. */
    number: number;
    /** The page has only the words. */
    plain?: boolean;
  }

  let { to, number, plain = false }: Props = $props();

  // A markdown page has no guide.
  const guide = getInstallGuide();
  const title = $derived.by(() => {
    const id = SHARED_GUIDE_IDS.find((shared) => guide?.inSetupGuide && shared === guide.id);
    return id && installSections(id).find((section) => section.id === to)?.title;
  });
</script>

<!-- The setup guide counts its own steps, so it names this one. -->
{#if title}
  “{title}”
{:else if plain}
  Step {number}
{:else}
  <a href="#{to}" class="text-primary hover:underline">Step {number}</a>
{/if}
