<!--
  Opens the choice of which temporary targets and overrides Loop Analysis also counts as exercise
  (ExerciseAdjustmentChoice). Not offered to a share or a guest link, which cannot read the list.
-->
<script lang="ts">
  import { page } from "$app/state";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import ExerciseAdjustmentChoice from "./ExerciseAdjustmentChoice.svelte";
  import { exerciseSources } from "./exercise-adjustment-labels.svelte";
  import { formatList } from "#lib/utils/formatting.js";

  let open = $state(false);
  const offered = $derived(page.data.isShareHost !== true && page.data.isGuestSession !== true);
</script>

{#if offered}
  <Dialog.Root bind:open>
    <Dialog.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button {...props} variant="link" size="sm" class="h-auto p-0">Select what counts as exercise</Button>
      {/snippet}
    </Dialog.Trigger>
    <Dialog.Content class="flex max-h-[min(85dvh,40rem)] flex-col sm:max-w-lg" data-testid="exercise-adjustment-picker">
      <Dialog.Header>
        <Dialog.Title>What counts as exercise</Dialog.Title>
        <Dialog.Description>
          Loop Analysis counts the time of {formatList(exerciseSources())} as exercise. Exercise entries from the careportal
          or from Trio are kept as notes without a duration, and are not counted. Select the temporary targets and overrides
          that you also use for exercise.
        </Dialog.Description>
      </Dialog.Header>
      <ExerciseAdjustmentChoice onsaved={() => (open = false)} />
    </Dialog.Content>
  </Dialog.Root>
{/if}
