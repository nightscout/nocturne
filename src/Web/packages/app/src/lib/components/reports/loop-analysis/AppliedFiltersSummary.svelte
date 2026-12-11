<!--
  The filters the API applied, on the page, so a printed or shared report says what it covers
  without the Filters panel.
-->
<script lang="ts">
  import type { AppliedExerciseAdjustments, LoopAnalysisMasks } from "#lib/api/index.js";
  import Funnel from "@lucide/svelte/icons/funnel";
  import { MASK_KEYS } from "./loop-analysis-filter";
  import { formatList, weekdayLabel } from "#lib/utils/formatting.js";
  import { maskLabels } from "./filter-labels.svelte";
  import ExerciseDefinition from "./ExerciseDefinition.svelte";

  let {
    applied,
    exercise = null,
  }: {
    applied: LoopAnalysisMasks | null | undefined;
    exercise?: AppliedExerciseAdjustments | null;
  } = $props();

  const days = $derived(applied?.days ?? []);
  const someDays = $derived(days.length > 0 && days.length < 7);
  const excluded = $derived.by(() => {
    const labels = maskLabels();
    return MASK_KEYS.filter((key) => applied?.[key]).map((key) => labels[key]);
  });
</script>

{#if applied && (someDays || applied.profileName || excluded.length > 0)}
  <p
    class="flex items-start gap-2 text-sm text-muted-foreground"
    data-testid="loop-analysis-applied-filters"
  >
    <Funnel class="mt-0.5 size-4 shrink-0" />
    <span>
      {#if someDays}Days: {formatList(days.map(weekdayLabel))}.{/if}
      {#if applied.profileName}Profile: {applied.profileName}.{/if}
      {#if excluded.length > 0}Time not used: {formatList(excluded)}.{/if}
      {#if applied.excludeExercise}<ExerciseDefinition applied={exercise} />{/if}
    </span>
  </p>
{/if}
