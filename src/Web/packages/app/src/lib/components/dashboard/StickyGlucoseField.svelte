<!--
  The field of the current glucose, which becomes a bar at the top of the screen as the page scrolls.
  Put it where the field has its place in the page. The bar stays to the end of <main>.
-->
<script lang="ts">
  import { prefersReducedMotion } from "svelte/motion";
  import { fade } from "svelte/transition";
  import { MediaQuery } from "svelte/reactivity";
  import { untrack, type Snippet } from "svelte";
  import type { ClassValue, HTMLAttributes } from "svelte/elements";
  import type { ChartJoin } from "./chart-join.svelte.js";
  import { followScroll } from "./glucose-bar.js";

  interface Props extends Omit<HTMLAttributes<HTMLElement>, "class" | "children"> {
    /** The field, a `GlucoseField`. */
    children: Snippet;
    /** Told what the bar covers, for the line that leaves it. */
    join?: ChartJoin;
    /** Of the place in the page. The other attributes go to the box that sticks. */
    class?: ClassValue;
  }

  const { children, join, class: className, ...rest }: Props = $props();

  const short = new MediaQuery("max-height: 479.98px");
  let lane = $state<HTMLElement>();
  let stick = $state<HTMLElement>();
  let above = $state<HTMLElement>();

  $effect(() => {
    if (!lane || !stick || !above) return;
    const bar = followScroll({
      lane,
      stick,
      above,
      join: () => join,
      short: () => short.current,
      reducedMotion: () => prefersReducedMotion.current,
    });
    $effect(() => {
      document.documentElement.toggleAttribute("data-low-screen", short.current);
      void prefersReducedMotion.current;
      untrack(bar.again);
    });
    return bar.stop;
  });
</script>

<div bind:this={lane} class={["lane", className]} in:fade={{ duration: 200 }}>
  <div bind:this={above} class="above"></div>
  <div bind:this={stick} data-slot="glucose-bar" class="stick" {...rest}>
    <div class="band"></div>
    {@render children()}
  </div>
</div>

<style>
  /* The box reaches to the end of the page, for the field to stick in, and takes no more room in it
     than the field. */
  .lane {
    display: flex;
    flex-direction: column;
    margin-bottom: calc(-1 * var(--below, 0px));
    pointer-events: none;
  }

  .lane::after {
    content: "";
    flex: none;
    height: var(--below, 0px);
  }

  /* As high as what is pinned above the bar, whose size can change with no scroll. */
  .above {
    position: absolute;
    visibility: hidden;
    height: var(--app-chrome-top, 0px);
  }

  .stick {
    position: sticky;
    flex: 1 0 auto;
    display: grid;
    z-index: 30;
  }

  .stick > :global(:not(.band)) {
    pointer-events: auto;
  }

  .stick,
  .stick > :global([data-slot="glucose-field"]) {
    border-radius: inherit;
  }

  /* Across the page behind the bar, whose sides <main> cuts off. */
  .band {
    position: absolute;
    inset: auto -100vw 0;
    height: var(--glucose-bar-height, 0px);
    border-bottom: 1px solid var(--border);
    background: var(--background);
    opacity: 0;
    transition: opacity 140ms;
  }

  .stick:global([data-stuck]) .band {
    opacity: 1;
    pointer-events: auto;
  }

  /* A chart's tooltip is at the end of the document, and one near the top would cover the value. */
  :global(body:has([data-slot="glucose-bar"][data-stuck]) .lc-tooltip-root) {
    z-index: 20;
  }
</style>
