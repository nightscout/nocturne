<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import CircleDot from "@lucide/svelte/icons/circle-dot";
  import { cubicOut } from "svelte/easing";
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { Connection } from "./progress.js";
  import { voice } from "./questions.svelte.js";
  import type { PictureNode } from "./types.js";

  interface Props {
    /** Says which parts are connected, for the map and the steps. */
    status?: boolean;
    /** What a part just connected. Its lines draw themselves one time. */
    lit?: readonly Connection[];
    /** The lines draw one after the other, from the sensor to the last screen. */
    sequence?: boolean;
  }

  let { status = false, lit = [], sequence = false }: Props = $props();

  const picture = $derived(guide.picture);
  const asker = $derived(guide.reading.asker);
  type Nodes = readonly PictureNode[];

  const every = ({ needs = [] }: PictureNode, test: (need: Connection) => boolean) =>
    needs.length > 0 && needs.every(test);
  const isOn = (node: PictureNode) => every(node, (need) => guide.connections.connected.has(need));
  /** Prepared outside Nocturne, or made, but no reading arrived yet. */
  const isReady = (node: PictureNode) => every(node, (need) => guide.connections.ready.has(need));
  const isLit = ({ needs = [] }: PictureNode) => needs.some((need) => lit.includes(need));
  // The parts behind an app are connected with that app.
  const throughOn = $derived(picture.through.some(isOn));
  const throughLit = $derived(picture.through.some(isLit));

  /** The line below a row carries every part above it, and is solid when one is connected. */
  const isAnyOn = (nodes: Nodes) => nodes.some(isOn);
  const isFirst = (nodes: Nodes) => nodes.filter(isOn).every(isLit);

  /** Milliseconds before the lines of each group, in the direction that the data goes. */
  const AFTER = { through: 0, sends: 500, shows: 1100 };
  type Group = keyof typeof AFTER;
  type Draw = "left" | "right" | "down";
  const HIDDEN: Record<Draw, (rest: number) => string> = {
    left: (rest) => `inset(0 0 0 ${rest}%)`,
    right: (rest) => `inset(0 ${rest}% 0 0)`,
    down: (rest) => `inset(0 0 ${rest}% 0)`,
  };
  /** Draws a solid line over the dashed one, in the direction that the data goes. */
  function draw(
    _: Element,
    { towards, fresh, group }: { towards: Draw; fresh: boolean; group: Group }
  ) {
    const moves = fresh && !prefersReducedMotion.current;
    return {
      delay: moves ? 250 + (sequence ? AFTER[group] : 0) : 0,
      duration: moves ? 600 : 0,
      easing: cubicOut,
      css: (_t: number, rest: number) => `clip-path: ${HIDDEN[towards](rest * 100)}`,
    };
  }

  const site = $derived(
    voice(asker, "Your Nocturne", `${asker.name}'s Nocturne`, "Their Nocturne")
  );
  const place = $derived.by(() => {
    const { hosting } = guide.reading.selections;
    if (!hosting) return undefined;
    return hosting === "hosted" ? "A provider runs it" : "On your own server";
  });
  const nocturne = $derived<PictureNode>({
    id: "nocturne",
    title: site,
    detail: place,
    needs: ["nocturne"],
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
    {#if status && isOn(node)}
      <span class="flex items-center gap-1 text-xs text-muted-foreground">
        <Check class="size-3 text-brand" aria-hidden="true" />
        Connected
      </span>
    {:else if status && isReady(node)}
      <span class="flex items-center gap-1 text-xs text-muted-foreground">
        <CircleDot class="size-3" aria-hidden="true" />
        Ready
      </span>
    {:else if node.detail}
      <span class="block text-xs text-muted-foreground">{node.detail}</span>
    {/if}
  </span>
{/snippet}

{#snippet line(group: Group, place: string, on: boolean, fresh: boolean, towards: Draw)}
  <span class="absolute border-dashed border-muted-foreground/50 {place}"></span>
  {#if on}
    <span class="absolute border-brand {place}" in:draw|global={{ towards, fresh, group }}></span>
  {/if}
{/snippet}

<!-- One line down the left side: the parts that send data join it above Nocturne, and the places
     that show data leave it below. A dashed line is planned; a solid line is connected. -->
<ul class="not-prose m-0 list-none p-0" aria-label="A picture of your setup">
  {#each picture.through as node, index (node.id)}
    <li class="relative flex min-h-14 items-center gap-3 pl-25" in:fade={enter}>
      {@render line(
        "through",
        index === 0
          ? "left-18 top-[calc(50%+0.75rem)] bottom-0 border-l-2"
          : "left-18 inset-y-0 border-l-2",
        throughOn,
        throughLit,
        "down"
      )}
      {@render line(
        "through",
        "left-18 top-1/2 h-3 w-7 rounded-tl-xl border-l-2 border-t-2",
        throughOn,
        throughLit,
        "left"
      )}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
  {#each picture.sends as node, index (node.id)}
    {@const above = picture.sends.slice(0, index + 1)}
    <li class="relative flex min-h-14 items-center gap-3 pl-13" in:fade={enter}>
      {@render line(
        "sends",
        index === 0
          ? "left-6 top-[calc(50%+0.75rem)] bottom-0 border-l-2"
          : "left-6 inset-y-0 border-l-2",
        isAnyOn(above),
        isFirst(above),
        "down"
      )}
      {@render line(
        "sends",
        "left-6 top-1/2 h-3 w-7 rounded-tl-xl border-l-2 border-t-2",
        isOn(node),
        isLit(node),
        "left"
      )}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
  <li class="flex min-h-14 items-center gap-3">
    <NodeTile node={{ logo: "nocturne" }} size="lg" />
    {@render label(nocturne)}
  </li>
  {#each picture.shows as node, index (node.id)}
    {@const below = picture.shows.slice(index)}
    <li class="relative flex min-h-14 items-center gap-3 pl-13" in:fade={enter}>
      {@render line(
        "shows",
        index === picture.shows.length - 1
          ? "left-6 top-0 bottom-[calc(50%+0.75rem)] border-l-2"
          : "left-6 inset-y-0 border-l-2",
        isAnyOn(below),
        isFirst(below),
        "down"
      )}
      {@render line(
        "shows",
        "left-6 bottom-1/2 h-3 w-7 rounded-bl-xl border-b-2 border-l-2",
        isOn(node),
        isLit(node),
        "right"
      )}
      <NodeTile {node} />
      {@render label(node)}
    </li>
  {/each}
</ul>
