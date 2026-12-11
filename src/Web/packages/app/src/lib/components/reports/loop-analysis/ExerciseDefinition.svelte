<!--
  What a Loop Analysis request counted as exercise, from its response; nothing until it answers. A
  share reads no marks, so its line has no marked or cleared count.
-->
<script lang="ts">
  import type { AppliedExerciseAdjustments } from "#lib/api/index.js";
  import { exerciseDefinition } from "./exercise-adjustment-labels.svelte";

  let {
    applied,
    class: className = "",
  }: { applied: AppliedExerciseAdjustments | null | undefined; class?: string } = $props();
</script>

{#if applied}
  <span class={className} data-testid="loop-analysis-exercise-definition"
    >{exerciseDefinition(applied)}</span
  >
{/if}
