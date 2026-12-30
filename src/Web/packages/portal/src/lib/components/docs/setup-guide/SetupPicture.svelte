<script lang="ts">
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import { voice } from "./questions.svelte.js";
  import type { PictureNode } from "./types.js";

  const picture = $derived(guide.picture);
  const asker = $derived(guide.reading.asker);
  const site = $derived(
    voice(asker, "Your Nocturne", `${asker.name}'s Nocturne`, "Their Nocturne")
  );
  const place = $derived.by(() => {
    const { hosting } = guide.reading.selections;
    if (!hosting) return undefined;
    return hosting === "hosted" ? "A provider runs it" : "On your own server";
  });
  const enter = $derived({ duration: prefersReducedMotion.current ? 0 : 400 });
</script>

{#snippet label(node: PictureNode)}
  <span class="min-w-0 py-2">
    <span
      class="block text-sm font-medium wrap-anywhere {node.empty
        ? 'text-muted-foreground'
        : 'text-foreground'}"
    >
      {node.title}
    </span>
    {#if node.detail}
      <span class="block text-xs text-muted-foreground">{node.detail}</span>
    {/if}
  </span>
{/snippet}

{#snippet line(place: string)}
  <span class="absolute border-dashed border-muted-foreground/50 {place}"></span>
{/snippet}

<!-- One line down the left side: the parts that send data join it above Nocturne, and the places
     that show data leave it below. -->
<ul class="not-prose m-0 list-none p-0" aria-label="A picture of your setup">
  {#each picture.through as node, index (node.id)}
    <li class="relative flex min-h-14 items-center gap-3 pl-25" in:fade={enter}>
      {@render line(
        index === 0
          ? "left-18 top-[calc(50%+0.75rem)] bottom-0 border-l-2"
          : "left-18 inset-y-0 border-l-2"
      )}
      {@render line("left-18 top-1/2 h-3 w-7 rounded-tl-xl border-l-2 border-t-2")}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
  {#each picture.sends as node, index (node.id)}
    <li class="relative flex min-h-14 items-center gap-3 pl-13" in:fade={enter}>
      {@render line(
        index === 0
          ? "left-6 top-[calc(50%+0.75rem)] bottom-0 border-l-2"
          : "left-6 inset-y-0 border-l-2"
      )}
      {@render line("left-6 top-1/2 h-3 w-7 rounded-tl-xl border-l-2 border-t-2")}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
  <li class="flex min-h-14 items-center gap-3">
    <NodeTile node={{ logo: "nocturne" }} size="lg" />
    {@render label({ id: "nocturne", title: site, detail: place })}
  </li>
  {#each picture.shows as node, index (node.id)}
    <li class="relative flex min-h-14 items-center gap-3 pl-13" in:fade={enter}>
      {@render line(
        index === picture.shows.length - 1
          ? "left-6 top-0 bottom-[calc(50%+0.75rem)] border-l-2"
          : "left-6 inset-y-0 border-l-2"
      )}
      {@render line("left-6 bottom-1/2 h-3 w-7 rounded-bl-xl border-b-2 border-l-2")}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
</ul>
