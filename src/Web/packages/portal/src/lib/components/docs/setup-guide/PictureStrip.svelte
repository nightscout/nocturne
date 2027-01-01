<script lang="ts">
  import { cubicOut } from "svelte/easing";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import { pictureText, rowsOf } from "./picture.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { PictureNode } from "./types.js";

  /** A phone shows this many logos without an overlap, and the whole way of the glucose. */
  const SENDS = 4;

  const sends = $derived(rowsOf(guide.picture.sends).map(({ node }) => node));
  const shows = $derived(guide.picture.shows);
  const showsFit = $derived(sends.length < SENDS - 1 ? 3 : sends.length < SENDS ? 2 : 1);
  const hasParts = $derived([...sends, ...shows].some((node) => !node.empty));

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

{#snippet more(count: number)}
  {#if count > 0}<span class="px-0.5 text-xs text-muted-foreground">+{count}</span>{/if}
{/snippet}

{#snippet side(nodes: readonly PictureNode[])}
  {#each nodes as node (`${node.id} ${node.title}`)}
    <!-- The place is there before its logo arrives, so the row has no gap. -->
    <span class="block rounded-lg bg-muted">
      <span class="block" in:travel><NodeTile {node} size="sm" /></span>
    </span>
  {/each}
{/snippet}

<!-- The picture for a phone: the same parts from left to right, without their names. With very large
text, the row is wider than the phone. -->
<div
  class="flex shrink-0 items-center gap-1 @max-[18rem]:shrink @max-[18rem]:flex-wrap"
  role="img"
  aria-label={
    hasParts ? `Your setup now. ${pictureText(guide.picture)}` : "Your setup is empty now"
  }
>
  <span class="flex items-center gap-1 @max-[18rem]:flex-wrap">
    {@render side(sends.slice(0, SENDS))}
    {@render more(sends.length - SENDS)}
  </span>
  <span class="w-2 border-t-2 border-dashed border-muted-foreground/50 sm:w-5"></span>
  <NodeTile node={{ logo: "nocturne" }} size="sm" />
  <span class="w-2 border-t-2 border-dashed border-muted-foreground/50 sm:w-5"></span>
  <span class="flex items-center gap-1 @max-[18rem]:flex-wrap">
    <!-- The newest ones stay. -->
    {@render more(shows.length - showsFit)}
    {@render side(shows.slice(-showsFit))}
  </span>
</div>
