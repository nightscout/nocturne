<!--
  The body of the exercise picker: every temporary target and override the person has used and
  their override presets that never ran. Mounted only while the picker is open, so the listing,
  which reads all of history, loads only then. A row ticked is one the API says counts
  (`countsAsExercise`); until a choice is saved, the rows that also meet the rule the API names
  (`suggested`) start ticked. An override named like exercise is ticked by its name, so it is
  saved as an opt-out when cleared, never as a mark. A viewer who cannot save sees the list
  read-only, with the reason first.
-->
<script lang="ts">
  import { goto } from "$app/navigation";
  import { page } from "$app/state";
  import type {
    ExerciseAdjustmentList,
    ExerciseAdjustmentRow,
  } from "#lib/api/index.js";
  import {
    getExerciseAdjustments,
    saveExerciseAdjustments,
  } from "#lib/api/generated/exerciseAdjustments.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { bgLabel, bgText } from "#lib/utils/formatting.js";
  import {
    adjustmentKindLabel,
    adjustmentName,
    adjustmentUse,
    adjustmentValues,
    nameReason,
  } from "./exercise-adjustment-labels.svelte";

  let { onsaved }: { onsaved: () => void } = $props();

  const list = getExerciseAdjustments();
  const rows = $derived(list.current?.adjustments ?? []);

  const demo = $derived(page.data.refusedAsDemoSubject === true);
  const clamped = $derived(page.data.limitTo24Hours === true);
  const canSave = $derived(
    !clamped &&
      canChangeTenantSettings(
        page.data.effectivePermissions,
        page.data.refusedAsDemoSubject
      )
  );

  const keyOf = (row: ExerciseAdjustmentRow) => row.identity?.key ?? "";
  const initial = (value: ExerciseAdjustmentList | undefined) =>
    (value?.adjustments ?? [])
      .filter((row) => row.countsAsExercise || (!value?.saved && row.suggested))
      .map(keyOf);

  let picked = $state<string[] | null>(null);
  const selected = $derived(picked ?? initial(list.current));
  let saving = $state(false);
  let saveError = $state<string | null>(null);

  function toggle(row: ExerciseAdjustmentRow, checked: boolean) {
    const key = keyOf(row);
    picked = checked
      ? [...selected.filter((k) => k !== key), key]
      : selected.filter((k) => k !== key);
  }

  async function save() {
    saving = true;
    saveError = null;
    try {
      const named = rows.filter((row) => row.identity && row.namedLikeExercise);
      const marked = rows
        .filter(
          (row) =>
            row.identity &&
            !row.namedLikeExercise &&
            selected.includes(keyOf(row))
        )
        .map((row) => row.identity!);
      const notExercise = named
        .filter((row) => !selected.includes(keyOf(row)))
        .map((row) => row.identity!);
      await saveExerciseAdjustments({ marked, notExercise });
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- reloads the current page's URL, already resolved
      await goto(page.url.toString(), { refreshAll: true, reset: false });
      onsaved();
    } catch (err) {
      saveError = remoteErrorMessage(
        err,
        "The change is not saved. Try again."
      );
    } finally {
      saving = false;
    }
  }
</script>

{#if !canSave}
  <p
    class="text-sm text-muted-foreground"
    data-testid="exercise-adjustment-read-only"
  >
    {#if demo}
      You cannot change this in the demo.
    {:else if clamped}
      You cannot change this, because you can see only the most recent history.
    {:else}
      Only members who can manage this site's settings can change this.
    {/if}
  </p>
{/if}

{#if list.current && !list.current.saved}
  <p class="text-sm text-muted-foreground">
    No selection is saved. Exercise records from apps and devices count. Until
    you save a selection, the only override that counts is one with an exercise
    word in its name. No temporary target counts.
    {#if canSave && list.current.raisedTargetMgdl != null}
      At the start, the list selects temporary targets of {bgText(
        list.current.raisedTargetMgdl
      )}
      {bgLabel()} or higher that are not for a low. It also selects overrides with
      less than 100% insulin.
    {/if}
  </p>
{/if}

{#if list.error}
  <p class="text-sm text-destructive">
    {remoteErrorMessage(
      list.error,
      "Cannot load the temporary targets and overrides."
    )}
  </p>
{:else if !list.current}
  <p class="text-sm text-muted-foreground" aria-busy="true">
    Loading the temporary targets and overrides.
  </p>
{:else if rows.length === 0}
  <p class="text-sm text-muted-foreground">
    No temporary targets or overrides are recorded.
  </p>
{:else}
  <ul
    class="-mx-1 min-h-0 flex-1 space-y-1 overflow-y-auto px-1"
    aria-label="Temporary targets and overrides"
  >
    {#each rows as row, index (keyOf(row))}
      {@const id = `exercise-adjustment-${index}`}
      {@const values = row.identity?.name ? adjustmentValues(row) : null}
      <li class="flex items-start gap-2 rounded-md px-1 py-1.5">
        <Checkbox
          {id}
          checked={canSave
            ? selected.includes(keyOf(row))
            : row.countsAsExercise === true}
          disabled={!canSave || saving}
          onCheckedChange={(checked) => toggle(row, checked === true)}
        />
        <div class="grid gap-0.5">
          <Label for={id} variant="option">{adjustmentName(row)}</Label>
          <span class="text-xs text-muted-foreground">
            {adjustmentKindLabel(row.identity?.kind)}{#if values}, {values}{/if}.
            {adjustmentUse(row)}.
          </span>
          {#if row.namedLikeExercise}
            <span
              class="text-xs text-muted-foreground"
              data-testid="exercise-adjustment-name-reason"
            >
              {nameReason(selected.includes(keyOf(row)))}
            </span>
          {/if}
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
      <Button {...props} variant="outline">
        {canSave ? "Cancel" : "Close"}
      </Button>
    {/snippet}
  </Dialog.Close>
  {#if canSave}
    <Button onclick={save} disabled={saving || !list.current}>Save</Button>
  {/if}
</Dialog.Footer>
