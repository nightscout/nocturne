<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import CircleDot from "@lucide/svelte/icons/circle-dot";
  import { cubicOut } from "svelte/easing";
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { guide } from "./guide.svelte.js";
  import { rowsOf, type PictureRow } from "./picture.svelte.js";
  import NodeTile from "./NodeTile.svelte";
  import type { Connection } from "./progress.js";
  import { voice, type Asker } from "./questions.svelte.js";
  import type { PictureNode } from "./types.js";

  interface Props {
    /** Says which parts are connected, for the map and the steps. */
    status?: boolean;
    /** What a part just connected. Its lines draw themselves one time. */
    lit?: readonly Connection[];
    /** The lines draw one after the other, from the sensor to the last screen. */
    sequence?: boolean;
    /** Whose setup it is. The printed page can leave out the name. */
    asker?: Pick<Asker, "self" | "name">;
  }

  let { status = false, lit = [], sequence = false, asker = guide.reading.asker }: Props = $props();

  const picture = $derived(guide.picture);
  type Nodes = readonly PictureNode[];

  const every = ({ needs = [] }: PictureNode, test: (need: Connection) => boolean) =>
    needs.length > 0 && needs.every(test);
  const isOn = (node: PictureNode) => every(node, (need) => guide.connections.connected.has(need));
  /** Prepared outside Nocturne, or made, but no reading arrived yet. */
  const isReady = (node: PictureNode) => every(node, (need) => guide.connections.ready.has(need));
  const isLit = ({ needs = [] }: PictureNode) => needs.some((need) => lit.includes(need));
  const rows = $derived(rowsOf(picture.sends));
  const deepest = $derived(Math.max(...rows.map(({ depth }) => depth)));

  /** The line below a row carries every part above it, and is solid when one is connected. */
  const isAnyOn = (nodes: Nodes) => nodes.some(isOn);
  const isFirst = (nodes: Nodes) => nodes.filter(isOn).every(isLit);

  /** Milliseconds before the lines of a part, in the direction that the data goes. */
  const STEP_MS = 500;
  /** The line of the part behind which each row stands, and the place of the row itself. */
  const LINE = ["left-6", "left-18", "left-30"];
  const INDENT = ["pl-13", "pl-25", "pl-37"];

  /** What the line below a row is for: each part above it, or the parts behind one other part. */
  function carried({ node, depth, beside }: PictureRow): { on: boolean; fresh: boolean } {
    // The parts behind an app are connected with that app.
    if (depth > 1) return { on: beside.some(isOn), fresh: beside.some(isLit) };
    const above = beside.slice(0, beside.indexOf(node) + 1);
    return { on: isAnyOn(above), fresh: isFirst(above) };
  }
  type Draw = "left" | "right" | "down";
  const HIDDEN: Record<Draw, (rest: number) => string> = {
    left: (rest) => `inset(0 0 0 ${rest}%)`,
    right: (rest) => `inset(0 ${rest}% 0 0)`,
    down: (rest) => `inset(0 0 ${rest}% 0)`,
  };
  /** Draws a solid line over the dashed one, in the direction that the data goes. */
  function draw(
    _: Element,
    { towards, fresh, after }: { towards: Draw; fresh: boolean; after: number }
  ) {
    const moves = fresh && !prefersReducedMotion.current;
    return {
      delay: moves ? 250 + (sequence ? after : 0) : 0,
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

{#snippet line(after: number, place: string, on: boolean, fresh: boolean, towards: Draw)}
  <span class="absolute border-dashed border-muted-foreground/50 {place}"></span>
  {#if on}
    <span class="absolute border-brand {place}" in:draw|global={{ towards, fresh, after }}></span>
  {/if}
{/snippet}

<!-- One line down the left side: the parts that send data join it above Nocturne, and the places
     that show data leave it below. A dashed line is planned; a solid line is connected. -->
<ul class="not-prose m-0 list-none p-0" aria-label="A picture of your setup">
  {#each rows as row (row.node.id)}
    {@const { node, depth, beside, to } = row}
    {@const at = LINE[depth - 1]}
    {@const { on, fresh } = carried(row)}
    {@const after = (deepest - depth) * STEP_MS}
    <li
      class={["relative flex min-h-14 items-center gap-3 print:min-h-11", INDENT[depth - 1]]}
      in:fade={enter}
    >
      {@render line(
        after,
        beside[0] === node
          ? `${at} top-[calc(50%+0.75rem)] bottom-0 border-l-2`
          : `${at} inset-y-0 border-l-2`,
        on,
        fresh,
        "down"
      )}
      {@render line(
        after,
        `${at} top-1/2 h-3 w-7 rounded-tl-xl border-l-2 border-t-2`,
        depth > 1 ? on : isOn(node),
        depth > 1 ? fresh : isLit(node),
        "left"
      )}
      <NodeTile {node} />
      {@render label(node)}
      {#if !node.empty && !node.silent}
        <span class="sr-only">Sends to {to?.title ?? site}</span>
      {/if}
    </li>
  {/each}
  <li class="flex min-h-14 items-center gap-3 print:min-h-12">
    <NodeTile node={{ logo: "nocturne" }} size="lg" />
    {@render label(nocturne)}
  </li>
  {#each picture.shows as node, index (node.id)}
    {@const below = picture.shows.slice(index)}
    <li class="relative flex min-h-14 items-center gap-3 pl-13 print:min-h-11" in:fade={enter}>
      {@render line(
        deepest * STEP_MS,
        index === picture.shows.length - 1
          ? "left-6 top-0 bottom-[calc(50%+0.75rem)] border-l-2"
          : "left-6 inset-y-0 border-l-2",
        isAnyOn(below),
        isFirst(below),
        "down"
      )}
      {@render line(
        deepest * STEP_MS,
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
