<script lang="ts">
  import { cubicOut } from "svelte/easing";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { PictureNode } from "./types.js";

  /** As many logos as a phone shows on each side without an overlap. The newest ones stay. */
  const FITS = 3;
  const newest = (nodes: readonly PictureNode[]) =>
    nodes.length > FITS ? nodes.slice(1 - FITS) : nodes;

  const sends = $derived([...guide.picture.through, ...guide.picture.sends]);
  const shows = $derived(guide.picture.shows);
  const names = $derived(
    [...sends, ...shows].filter((node) => !node.empty).map((node) => node.title)
  );

  /** The logo of a new answer goes one time from its card to its place in the picture. */
  function travel(tile: Element) {
    const from = guide.travelsFrom;
    guide.travelsFrom = undefined;
    if (!from || prefersReducedMotion.current) return { duration: 0 };
    const to = tile.getBoundingClientRect();
    const x = from.x + from.width / 2 - (to.x + to.width / 2);
    const y = from.y + from.height / 2 - (to.y + to.height / 2);
    const scale = from.width / to.width - 1;
    return {
      duration: 550,
      easing: cubicOut,
      css: (_t: number, rest: number) =>
        `position: relative; z-index: 20; transform: translate(${x * rest}px, ${y * rest}px) scale(${1 + scale * rest})`,
    };
  }
</script>

{#snippet side(nodes: readonly PictureNode[])}
  <span class="flex items-center gap-1 @max-[18rem]:flex-wrap">
    {#if nodes.length > FITS}
      <span class="px-0.5 text-xs text-muted-foreground">+{nodes.length - FITS + 1}</span>
    {/if}
    {#each newest(nodes) as node (`${node.id} ${node.title}`)}
      <!-- The place is there before its logo arrives, so the row has no gap. -->
      <span class="block rounded-lg bg-muted">
        <span class="block" in:travel><NodeTile {node} size="sm" /></span>
      </span>
    {/each}
  </span>
{/snippet}

<!-- The picture for a phone: the same parts from left to right, without their names. With very large
text, the row is wider than the phone. -->
<div
  class="flex shrink-0 items-center gap-1 @max-[18rem]:shrink @max-[18rem]:flex-wrap"
  role="img"
  aria-label={names.length > 0 ? `Your setup now: ${names.join(", ")}` : "Your setup is empty now"}
>
  {@render side(sends)}
  <span class="w-2 border-t-2 border-dashed border-muted-foreground/50 sm:w-5"></span>
  <NodeTile node={{ logo: "nocturne" }} size="sm" />
  <span class="w-2 border-t-2 border-dashed border-muted-foreground/50 sm:w-5"></span>
  {@render side(shows)}
</div>
