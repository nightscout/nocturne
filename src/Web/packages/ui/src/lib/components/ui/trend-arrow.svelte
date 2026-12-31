<script lang="ts">
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import { directionArrowCount, directionGlyph, directionRotation } from "../../glucose";

  interface Props {
    direction: string;
    /** Glyph size in px, already scaled by the caller, or a CSS length. */
    size: number | string;
    strokeWidth?: number;
  }

  let { direction, size, strokeWidth }: Props = $props();

  const length = $derived(typeof size === "number" ? `${size}px` : size);

  const rotation = $derived(directionRotation(direction));
  const arrowCount = $derived(directionArrowCount(direction));
  const arrowIndices = $derived([...Array(arrowCount).keys()]);
</script>

{#if rotation === null}
  <span class="text-(length:--arrow-size) leading-none" style="--arrow-size: {length}">
    {directionGlyph(direction)}
  </span>
{:else}
  {#each arrowIndices as index (index)}
    <ArrowUp
      {strokeWidth}
      class="size-(--arrow-size) rotate-(--arrow-angle) {index < arrowCount - 1
        ? 'mr-(--arrow-overlap)'
        : ''}"
      style="--arrow-size: {length}; --arrow-angle: {rotation}deg; --arrow-overlap: calc({length} * -0.3)"
    />
  {/each}
{/if}
