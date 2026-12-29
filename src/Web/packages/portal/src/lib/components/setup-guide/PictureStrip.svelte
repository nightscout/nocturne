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
  class="flex items-center"
  role="img"
  aria-label={names.length > 0 ? `Your setup now: ${names.join(", ")}` : "Your setup is empty now"}
>
  <span class="flex -space-x-2">
    {#each sends as node (node.id)}
      <NodeTile {node} size="sm" class="ring-2 ring-background" />
    {/each}
  </span>
  <span class="w-5 border-t-2 border-dashed border-muted-foreground/50"></span>
  <NodeTile node={{ logo: "nocturne.png" }} size="sm" />
  <span class="w-5 border-t-2 border-dashed border-muted-foreground/50"></span>
  <span class="flex -space-x-2">
    {#each guide.picture.shows as node (node.id)}
      <NodeTile {node} size="sm" class="ring-2 ring-background" />
    {/each}
  </span>
</div>
