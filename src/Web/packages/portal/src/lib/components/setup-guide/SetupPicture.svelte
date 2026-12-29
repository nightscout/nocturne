<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { PictureNode } from "./types.js";

  interface Props {
    /** Says which parts are connected, for the map and the steps. */
    status?: boolean;
  }

  let { status = false }: Props = $props();

  const connected = $derived(
    new Set(
      guide.plan.chapters
        .filter((chapter) => guide.finished(chapter))
        .flatMap((chapter) => chapter.connects)
    )
  );
  const picture = $derived(guide.picture);
  const isOn = (node: PictureNode) =>
    connected.has(node.id) || (node.id === "computer" && guide.glucoseShows);
  const line = (on: boolean) => (on ? "border-brand" : "border-dashed border-muted-foreground/50");
  // The parts behind an app are connected with that app.
  const throughOn = $derived(connected.has("aid"));
  const anyIn = $derived(picture.sends.some(isOn));
  const site = $derived(
    guide.self ? "Your Nocturne" : guide.name ? `${guide.name}'s Nocturne` : "Their Nocturne"
  );
  const place = $derived(
    guide.has("hosting", "managed")
      ? "A provider runs it"
      : guide.has("hosting", "self-host")
        ? "On your own server"
        : undefined
  );
  const enter = $derived({ duration: prefersReducedMotion.current ? 0 : 400 });
</script>

{#snippet label(node: PictureNode, on: boolean)}
  <span class="min-w-0 py-2">
    <span
      class="block text-sm font-medium wrap-anywhere {node.empty
        ? 'text-muted-foreground'
        : 'text-foreground'}"
    >
      {node.title}
    </span>
    {#if status && on}
      <span class="flex items-center gap-1 text-xs text-muted-foreground">
        <Check class="size-3 text-brand" aria-hidden="true" />
        Connected
      </span>
    {:else if node.detail}
      <span class="block text-xs text-muted-foreground">{node.detail}</span>
    {/if}
  </span>
{/snippet}

<!-- One line down the left side: the parts that send data join it above Nocturne, and the places
     that show data leave it below. A dashed line is planned; a solid line is connected. -->
<ul class="not-prose m-0 list-none p-0" aria-label="A picture of your setup">
  {#each picture.through as node, index (node.id)}
    <li class="relative flex items-center gap-3 pl-25" in:fade={enter}>
      {#if index > 0}
        <span class="absolute left-18 top-0 h-1/2 border-l-2 {line(throughOn)}"></span>
      {/if}
      <span
        class="absolute left-18 top-1/2 h-1/2 w-7 rounded-tl-xl border-l-2 border-t-2 {line(
          throughOn
        )}"
      ></span>
      <NodeTile {node} />
      {@render label(node, throughOn)}
    </li>
  {/each}
  {#each picture.sends as node, index (node.id)}
    <li class="relative flex items-center gap-3 pl-13" in:fade={enter}>
      {#if index > 0}
        <span class="absolute left-6 top-0 h-1/2 border-l-2 {line(anyIn)}"></span>
      {/if}
      <span
        class="absolute left-6 top-1/2 h-1/2 w-7 rounded-tl-xl border-l-2 border-t-2 {line(
          isOn(node) || (anyIn && index > 0)
        )}"
      ></span>
      <NodeTile {node} />
      {@render label(node, isOn(node))}
    </li>
  {/each}
  <li class="flex items-center gap-3">
    <NodeTile node={{ logo: "nocturne.png" }} size="lg" />
    {@render label({ id: "nocturne", title: site, detail: place }, connected.has("nocturne"))}
  </li>
  {#each picture.shows as node, index (node.id)}
    <li class="relative flex items-center gap-3 pl-13" in:fade={enter}>
      <span
        class="absolute left-6 top-0 h-1/2 w-7 rounded-bl-xl border-b-2 border-l-2 {line(
          isOn(node)
        )}"
      ></span>
      {#if index < picture.shows.length - 1}
        <span
          class="absolute left-6 top-1/2 h-1/2 border-l-2 {line(
            picture.shows.slice(index + 1).some(isOn)
          )}"
        ></span>
      {/if}
      <NodeTile {node} />
      {@render label(node, isOn(node))}
    </li>
  {/each}
</ul>
