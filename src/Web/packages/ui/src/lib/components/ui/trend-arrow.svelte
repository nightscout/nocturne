<script lang="ts">
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import { directionArrowCount, directionGlyph, directionRotation } from "../../glucose";

  interface Props {
    direction: string;
    /** Glyph size in px, already scaled by the caller. */
    size: number;
  }

  let { direction, size }: Props = $props();

  const rotation = $derived(directionRotation(direction));
  const arrowCount = $derived(directionArrowCount(direction));
  const arrowIndices = $derived([...Array(arrowCount).keys()]);
</script>

{#if rotation === null}
  <span class="text-(length:--arrow-size) leading-none" style="--arrow-size: {size}px">
    {directionGlyph(direction)}
  </span>
{:else}
  {#each arrowIndices as index (index)}
    <ArrowUp
      class="size-(--arrow-size) rotate-(--arrow-angle) {index < arrowCount - 1
        ? 'mr-(--arrow-overlap)'
        : ''}"
      style="--arrow-size: {size}px; --arrow-angle: {rotation}deg; --arrow-overlap: {-0.3 * size}px"
    />
  {/each}
{/if}
