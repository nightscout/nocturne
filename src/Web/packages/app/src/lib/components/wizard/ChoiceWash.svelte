<script lang="ts">
  import { Artwork, seedFromName } from "water-ui";
  import { washInterior } from "#lib/watercolour-wash.js";
  import { incidentalWatercolour } from "#lib/watercolour-deferral.svelte.js";

  interface Props {
    /** The choice the card stands for, which gives a painted wash its shape. */
    name: string;
    selected: boolean;
    /**
     * Draws the library's fixed picture, faded in, on every card. Without it, a card draws a
     * painted wash once the paint engine is ready and has room for it, and the fixed picture before
     * that.
     */
    still?: boolean;
  }

  let { name, selected, still = false }: Props = $props();

  const wash = incidentalWatercolour();
</script>

<!--
  The watercolour fill of a chosen card. Its place is a card that is `relative isolate
  overflow-hidden`, before copy that is `relative`.
-->
{#if selected && wash.shown}
  <span
    aria-hidden="true"
    data-choice-wash
    class={[
      "pointer-events-none absolute inset-0 opacity-45 dark:opacity-30",
      // Dark in every scheme, and without `.dark` in a light one: DARK_ONLY_COLOR_THEMES.
      "in-[.nightscout-theme]:opacity-30",
      still && "animate-in fade-in-0 duration-300 motion-reduce:animate-none",
    ]}
  >
    <Artwork
      artwork="wash"
      palette="water"
      seed={seedFromName(name)}
      mode={still ? "static" : undefined}
      fit="fill"
      crop={washInterior}
      class="watercolour-incidental size-full"
    />
  </span>
{/if}
