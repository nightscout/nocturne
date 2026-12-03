<!--
  The temporary targets and overrides Loop Analysis also counts as exercise, besides exercise
  entries: every one the person has used and their override presets that never ran. Until the
  person saves, nothing counts; the rows ticked at the start meet the rule the API names
  (`suggested`). Saving reloads the report, since every page reads the choice.
-->
<script lang="ts">
  import { goto } from "$app/navigation";
  import { page } from "$app/state";
  import type { ExerciseAdjustmentList, ExerciseAdjustmentRow } from "#lib/api/index.js";
  import {
    getExerciseAdjustments,
    saveExerciseAdjustments,
  } from "#lib/api/generated/exerciseAdjustments.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { bgLabel, bgText } from "#lib/utils/formatting.js";
  import { adjustmentKindLabel, adjustmentName, adjustmentUse, adjustmentValues } from "./exercise-adjustment-labels.svelte";

  interface Props {
    /** The viewer sees only the most recent history, and so cannot change the choice. */
    clamped: boolean;
  }

  let { clamped }: Props = $props();

  const list = getExerciseAdjustments();
  const rows = $derived(list.current?.adjustments ?? []);

  let open = $state(false);
  let selected = $state<string[]>([]);
  let saving = $state(false);
  let saveError = $state<string | null>(null);

  const keyOf = (row: ExerciseAdjustmentRow) => row.identity?.key ?? "";

  function start(value: ExerciseAdjustmentList | undefined) {
    selected = (value?.adjustments ?? [])
      .filter((row) => (value?.saved ? row.marked : row.suggested))
      .map(keyOf);
    saveError = null;
  }

  function toggle(row: ExerciseAdjustmentRow, checked: boolean) {
    const key = keyOf(row);
    selected = checked ? [...selected.filter((k) => k !== key), key] : selected.filter((k) => k !== key);
  }

  async function save() {
    saving = true;
    saveError = null;
    try {
      const marked = rows
        .filter((row) => row.identity && selected.includes(keyOf(row)))
        .map((row) => row.identity!);
      await saveExerciseAdjustments({ marked });
      open = false;
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- reloads the current page's URL, already resolved
      await goto(page.url.toString(), { refreshAll: true, noScroll: true, keepFocus: true });
    } catch (err) {
      saveError = remoteErrorMessage(err, "The change is not saved. Try again.");
    } finally {
      saving = false;
    }
  }
</script>

<Dialog.Root
  bind:open
  onOpenChange={(next: boolean) => {
    if (next) start(list.current);
  }}
>
  <Dialog.Trigger>
    {#snippet child({ props }: { props: Record<string, unknown> })}
      <Button {...props} variant="link" size="sm" class="h-auto p-0" disabled={!list.current}>
        Select what counts as exercise
      </Button>
    {/snippet}
  </Dialog.Trigger>
  <Dialog.Content class="flex max-h-[min(85dvh,40rem)] flex-col sm:max-w-lg" data-testid="exercise-adjustment-picker">
    <Dialog.Header>
      <Dialog.Title>What counts as exercise</Dialog.Title>
      <Dialog.Description>
        Loop Analysis counts the time of exercise entries as exercise. Select the temporary targets and overrides
        that you also use for exercise.
      </Dialog.Description>
    </Dialog.Header>

    {#if list.current && !list.current.saved}
      <p class="text-sm text-muted-foreground">
        No selection is saved. Until you save, only exercise entries count as exercise.
        {#if list.current.raisedTargetMgdl != null}
          At the start, the selected items are temporary targets of {bgText(list.current.raisedTargetMgdl)}
          {bgLabel()} or higher and overrides with less than 100% insulin.
        {/if}
      </p>
    {/if}
    {#if clamped}
      <p class="text-sm text-muted-foreground">You cannot change this, because you can see only the most recent history.</p>
    {/if}

    {#if list.error}
      <p class="text-sm text-destructive">{remoteErrorMessage(list.error, "Cannot load the temporary targets and overrides.")}</p>
    {:else if rows.length === 0}
      <p class="text-sm text-muted-foreground">No temporary targets or overrides are recorded.</p>
    {:else}
      <ul class="-mx-1 min-h-0 flex-1 space-y-1 overflow-y-auto px-1" aria-label="Temporary targets and overrides">
        {#each rows as row, index (keyOf(row))}
          {@const id = `exercise-adjustment-${index}`}
          {@const values = row.identity?.name ? adjustmentValues(row) : null}
          <li class="flex items-start gap-2 rounded-md px-1 py-1.5">
            <Checkbox
              {id}
              checked={selected.includes(keyOf(row))}
              disabled={clamped || saving}
              onCheckedChange={(checked) => toggle(row, checked === true)}
            />
            <div class="grid gap-0.5">
              <Label for={id} variant="option">{adjustmentName(row)}</Label>
              <span class="text-xs text-muted-foreground">
                {adjustmentKindLabel(row.identity?.kind)}{#if values}, {values}{/if}. {adjustmentUse(row)}.
              </span>
            </div>
          </li>
        {/each}
      </ul>
    {/if}

    {#if saveError}
      <p class="text-sm text-destructive" role="alert">{saveError}</p>
    {/if}

    <Dialog.Footer>
      <Dialog.Close>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button {...props} variant="outline">{clamped ? "Close" : "Cancel"}</Button>
        {/snippet}
      </Dialog.Close>
      {#if !clamped}
        <Button onclick={save} disabled={saving || !list.current}>Save</Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
