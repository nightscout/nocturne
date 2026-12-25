<!--
  The custom report pages. On a touch device the very small buttons and the toggles on them are at
  least 44px tall too, so a finger can hit them. A control set in a line of text (`data-touch-hit`)
  keeps its size and gets a 44px tall area to hit around it, so the text does not move. Text that
  holds such controls gets 44px lines, so when it wraps, the area of one line does not cover the
  controls of the line above.
-->
<script lang="ts">
  import type { Snippet } from "svelte";

  let { children }: { children: Snippet } = $props();
</script>

<div class="touch-targets">
  {@render children()}
</div>

<style>
  @media (pointer: coarse) {
    .touch-targets :global(:is(button, a):is(.h-7, .size-7)),
    .touch-targets :global([data-slot="toggle-group-item"]) {
      min-height: 2.75rem;
    }
    .touch-targets :global(:is(button, a).size-7) {
      min-width: 2.75rem;
    }
    .touch-targets :global(:has(> [data-touch-hit])) {
      line-height: 2.75rem;
    }
    .touch-targets :global([data-touch-hit]) {
      position: relative;
    }
    .touch-targets :global([data-touch-hit])::after {
      content: "";
      position: absolute;
      inset-inline: 0;
      top: 50%;
      height: 2.75rem;
      translate: 0 -50%;
    }
  }
</style>
