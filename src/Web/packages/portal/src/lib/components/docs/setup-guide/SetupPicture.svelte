<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import CircleDot from "@lucide/svelte/icons/circle-dot";
  import { cubicOut } from "svelte/easing";
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { PictureNode } from "./types.js";

  interface Props {
    /** Says which parts are connected, for the map and the steps. */
    status?: boolean;
    /** The parts that a chapter just connected. Their lines draw themselves one time. */
    lit?: string[];
    /** The lines draw one after the other, from the sensor to the last screen. */
    sequence?: boolean;
  }

  let { status = false, lit = [], sequence = false }: Props = $props();

  const connected = $derived(
    new Set(
      guide.plan.chapters
        .filter((chapter) => guide.finished(chapter))
        .flatMap((chapter) => chapter.connects)
    )
  );
  /** Prepared outside Nocturne, or made, but no reading arrived yet. */
  const prepared = $derived(
    new Set(
      guide.plan.chapters
        .filter((chapter) => guide.finished(chapter))
        .flatMap((chapter) => chapter.readies ?? [])
    )
  );
  const picture = $derived(guide.picture);
  const isOn = (node: PictureNode) =>
    connected.has(node.id) || (node.id === "computer" && guide.glucoseShows);
  // The parts behind an app are connected with that app.
  const throughOn = $derived(connected.has("aid"));
  const throughLit = $derived(lit.includes("aid"));

  /** The line below row `index` carries every part above it, and is solid when one is connected. */
  const isAnyOn = (nodes: PictureNode[]) => nodes.some(isOn);
  const isFirst = (nodes: PictureNode[]) => nodes.filter(isOn).every(({ id }) => lit.includes(id));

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

{#snippet label(node: PictureNode, on: boolean, ready: boolean)}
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
    {:else if status && ready}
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
      {@render label(node, throughOn, prepared.has("aid"))}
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
        lit.includes(node.id),
        "left"
      )}
      <NodeTile {node} />
      {@render label(node, isOn(node), prepared.has(node.id))}
    </li>
  {/each}
  <li class="flex min-h-14 items-center gap-3">
    <NodeTile node={{ logo: "nocturne.png" }} size="lg" />
    {@render label(
      { id: "nocturne", title: site, detail: place },
      connected.has("nocturne"),
      prepared.has("nocturne")
    )}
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
        lit.includes(node.id),
        "right"
      )}
      <NodeTile {node} />
      {@render label(node, isOn(node), prepared.has(node.id))}
    </li>
  {/each}
</ul>
