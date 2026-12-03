<!--
  What Loop Analysis counts as exercise: exercise entries and the temporary targets and overrides
  marked in the exercise picker. Shows nothing until the list is read.
-->
<script lang="ts">
  import { getExerciseAdjustments } from "#lib/api/generated/exerciseAdjustments.generated.remote.js";
  import { exerciseDefinition } from "./exercise-adjustment-labels.svelte";

  let { class: className = "" }: { class?: string } = $props();

  const list = getExerciseAdjustments();
</script>

{#if list.current}
  <span class={className} data-testid="loop-analysis-exercise-definition">{exerciseDefinition(list.current)}</span>
{/if}
