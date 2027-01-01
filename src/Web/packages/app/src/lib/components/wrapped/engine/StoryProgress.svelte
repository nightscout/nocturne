<!-- The night so far: a segment per chapter, filling as its entries play. The player announces the position. -->
<script lang="ts">
  import { segmentFill } from "./story.js";

  interface Props {
    groups: readonly (readonly number[])[];
    current: number;
    /** How far through the current entry, 0 to 1. */
    progress: number;
  }

  let { groups, current, progress }: Props = $props();
</script>

<div class="progress" aria-hidden="true" data-testid="wrapped-progress">
  {#each groups as group (group[0])}
    <span class="segment flex-(--span)" style:--span={group.length}>
      <i class="scale-x-(--fill)" style:--fill={segmentFill(group, current, progress)}></i>
    </span>
  {/each}
</div>

<style>
  .progress {
    display: flex;
    gap: 4px;
  }
  .segment {
    height: 3px;
    border-radius: 2px;
    overflow: hidden;
    background: color-mix(in oklab, var(--story-ink) 24%, transparent);
  }
  .segment i {
    display: block;
    height: 100%;
    background: var(--story-ink);
    transform-origin: left;
  }
  @media (forced-colors: active) {
    .segment {
      height: 6px;
      border: 1px solid CanvasText;
    }
    .segment i {
      background: CanvasText;
    }
  }
</style>
