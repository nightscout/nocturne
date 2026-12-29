<script lang="ts">
  import { guide } from "./guide.svelte.js";
  import NodeTile from "./NodeTile.svelte";

  const sends = $derived([...guide.picture.through, ...guide.picture.sends]);
  const names = $derived(
    [...sends, ...guide.picture.shows].filter((node) => !node.empty).map((node) => node.title)
  );
</script>

<!-- The picture for a phone: the same parts from left to right, without their names. -->
<div
  class="flex shrink-0 items-center"
  role="img"
  aria-label={names.length > 0 ? `Your setup now: ${names.join(", ")}` : "Your setup is empty now"}
>
  <span class="flex {sends.length > 2 ? '-space-x-5' : '-space-x-2'}">
    {#each sends as node (node.id)}
      <NodeTile {node} size="sm" class="ring-2 ring-background" />
    {/each}
  </span>
  <span class="w-3 border-t-2 sm:w-5 border-dashed border-muted-foreground/50"></span>
  <NodeTile node={{ logo: "nocturne.png" }} size="sm" />
  <span class="w-3 border-t-2 sm:w-5 border-dashed border-muted-foreground/50"></span>
  <span class="flex {guide.picture.shows.length > 2 ? '-space-x-5' : '-space-x-2'}">
    {#each guide.picture.shows as node (node.id)}
      <NodeTile {node} size="sm" class="ring-2 ring-background" />
    {/each}
  </span>
</div>
