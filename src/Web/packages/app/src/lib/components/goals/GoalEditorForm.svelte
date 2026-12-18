<!--
  The body of the goal editor: the measure (GoalMeasurePicker), then the goal's terms. Presets and facts are the API's,
  and so is which fact has a goal in force. The preview shows the fact's value now beside the goal's pin. It states no
  judgement: that is the API's, of a saved goal. It starts again each time the sheet mounts it.
-->
<script lang="ts">
  import { page } from "$app/state";
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    GoalComparison,
    GoalFigureData,
    GoalOutcome,
    GoalState,
    type GoalView,
  } from "@nocturne/api-client";
  import {
    createGoal,
    getGoalFacts,
    getGoalFigure,
    proposeNextStep,
  } from "#lib/api/generated/goals.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { SheetFooter } from "#lib/components/ui/sheet/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import GoalMeasurePicker from "./GoalMeasurePicker.svelte";
  import GoalPin from "./GoalPin.svelte";
  import { figureNote, goalRefusals } from "./goal-editor-phrases.svelte.js";
  import {
    dayChoices,
    draftOfFact,
    draftOfNextStep,
    draftOfPreset,
    entersTenths,
    fieldErrorsOf,
    isComplete,
    requestOf,
    storedValue,
    termsOf,
    type GoalDraft,
    type GoalFieldErrors,
  } from "./goal-editor.js";
  import {
    figureParts,
    goalRule,
    measureName,
    setStepLine,
    unitLabel,
    type PinnedGoal,
  } from "./goal-phrases.svelte.js";

  interface Props {
    /** An owner sets a goal, in force at once; any other reader proposes one. */
    isOwner: boolean;
    /** The goal the form writes the next step of; null for a new goal. */
    follows: GoalView | null;
    /** What the submit button says, which is the sheet's title for a next step. */
    action: string;
    onsaved: (goal: GoalView) => void;
    oncancel: () => void;
  }

  const { isOwner, follows, action, onsaved, oncancel }: Props = $props();

  // The form edits its own draft, from the goal it was mounted to follow.
  // svelte-ignore state_referenced_locally
  let draft = $state<GoalDraft | null>(
    follows ? draftOfNextStep(follows, glucoseUnits.current) : null
  );
  let busy = $state(false);
  let fieldErrors = $state<GoalFieldErrors | null>(null);
  let failure = $state<string | null>(null);

  const factsQuery = $derived(follows ? null : getGoalFacts());
  const catalogue = $derived(factsQuery?.current);
  const granted = $derived(page.data.effectivePermissions ?? []);

  const figureQuery = $derived(
    draft
      ? getGoalFigure({
          dataset: draft.measure.dataset,
          field: draft.measure.field,
          days: draft.days,
        })
      : null
  );
  const figure = $derived(figureQuery?.current);
  const stored = $derived(draft ? storedValue(draft, glucoseUnits.current) : null);
  const unit = $derived(draft ? unitLabel(draft.measure) : "");
  const tenths = $derived(!!draft && entersTenths(draft.measure.glucose, glucoseUnits.current));

  /** The draft as a pin draws it: the fact's value now, and no judgement of it. */
  const pinned = $derived.by((): PinnedGoal | null => {
    if (!draft || !figure || stored == null) return null;
    return {
      unit: figure.unit,
      glucose: figure.glucose,
      comparison: draft.comparison,
      value: stored,
      dueOn: draft.dueOn || undefined,
      state: GoalState.Proposed,
      scaleMax: figure.scaleMax,
      color: figure.color,
      progress:
        figure.value == null
          ? undefined
          : {
              value: figure.value,
              outcome:
                figure.data === GoalFigureData.TooLittleData
                  ? GoalOutcome.TooLittleData
                  : undefined,
            },
    };
  });

  async function submit(event: SubmitEvent) {
    event.preventDefault();
    if (!draft || !isComplete(draft) || busy) return;
    busy = true;
    fieldErrors = null;
    failure = null;
    try {
      const units = glucoseUnits.current;
      const saved = draft.followsId
        ? await proposeNextStep({ goalId: draft.followsId, request: termsOf(draft, units) })
        : await createGoal(requestOf(draft, units));
      onsaved(saved);
    } catch (err) {
      fieldErrors = fieldErrorsOf(err);
      if (!fieldErrors)
        failure = describeSubmitError(
          err,
          "Could not save the goal. Try again.",
          goalRefusals(isOwner)
        );
      else if (fieldErrors.other.length > 0) failure = fieldErrors.other.join(" ");
    }
    busy = false;
  }
</script>

{#snippet fieldError(id: string, messages: string[] | undefined)}
  {#if messages?.length}
    <p {id} class="text-sm text-destructive" role="alert">{messages.join(" ")}</p>
  {/if}
{/snippet}

{#if !draft}
  {#if factsQuery?.error}
    <p class="p-4 text-sm" role="alert">
      {remoteErrorMessage(factsQuery.error, "Could not get the measures. Try again.")}
    </p>
  {:else if !catalogue}
    <div class="p-4"><Skeleton class="h-40 w-full" /></div>
  {:else}
    <GoalMeasurePicker
      {catalogue}
      {isOwner}
      {granted}
      onpreset={({ preset, listed }) =>
        (draft = draftOfPreset(preset, listed.fact, glucoseUnits.current))}
      onfact={(fact) => (draft = draftOfFact(fact))}
    />
  {/if}
{:else}
  <form class="flex flex-1 flex-col" onsubmit={submit} novalidate data-testid="goal-form">
    <div class="space-y-5 p-4">
      <div class="space-y-1">
        <div class="flex items-start justify-between gap-3">
          <div>
            <p class="text-xs text-muted-foreground">Measure</p>
            <p class="text-sm font-medium" data-testid="goal-measure">{draft.measure.label}</p>
          </div>
          {#if !follows}
            <Button type="button" variant="ghost" size="sm" onclick={() => (draft = null)}
              >Change</Button
            >
          {/if}
        </div>
        {@render fieldError("goal-measure-error", fieldErrors?.measure)}
      </div>

      <div class="space-y-2">
        <span id="goal-comparison-label" class="text-sm font-medium">Goal</span>
        <div class="flex flex-wrap items-center gap-2">
          <ToggleGroup.Root
            type="single"
            variant="segmented"
            size="sm"
            value={draft.comparison}
            onValueChange={(value) => {
              if (draft && (value === GoalComparison.AtLeast || value === GoalComparison.AtMost))
                draft.comparison = value;
            }}
            aria-labelledby="goal-comparison-label"
          >
            <ToggleGroup.Item value={GoalComparison.AtLeast}>At least</ToggleGroup.Item>
            <ToggleGroup.Item value={GoalComparison.AtMost}>At most</ToggleGroup.Item>
          </ToggleGroup.Root>
          <div class="flex items-center gap-1.5">
            <Input
              id="goal-value"
              type="number"
              inputmode="decimal"
              step={tenths ? 0.1 : "any"}
              bind:value={draft.value}
              aria-label="Value"
              aria-invalid={fieldErrors?.value.length ? "true" : undefined}
              aria-describedby={fieldErrors?.value.length ? "goal-value-error" : undefined}
              class="w-24 tabular-nums"
            />
            {#if unit}
              <span class="text-sm text-muted-foreground" data-testid="goal-unit">{unit}</span>
            {/if}
          </div>
        </div>
        {@render fieldError("goal-comparison-error", fieldErrors?.comparison)}
        {@render fieldError("goal-value-error", fieldErrors?.value)}
      </div>

      <div class="space-y-2">
        <span id="goal-days-label" class="text-sm font-medium">Over the last</span>
        <ToggleGroup.Root
          type="single"
          variant="segmented"
          size="sm"
          value={String(draft.days)}
          onValueChange={(value) => {
            if (draft && value) draft.days = Number(value);
          }}
          aria-labelledby="goal-days-label"
          aria-describedby={fieldErrors?.days.length ? "goal-days-error" : undefined}
        >
          {#each dayChoices(follows?.days ?? draft.days) as days (days)}
            <ToggleGroup.Item value={String(days)}>
              {plural(days, ["# day", "# days"])}
            </ToggleGroup.Item>
          {/each}
        </ToggleGroup.Root>
        {@render fieldError("goal-days-error", fieldErrors?.days)}
      </div>

      <div class="space-y-2">
        <Label for="goal-due">Due date (optional)</Label>
        <Input
          id="goal-due"
          type="date"
          bind:value={draft.dueOn}
          aria-invalid={fieldErrors?.dueOn.length ? "true" : undefined}
          aria-describedby={fieldErrors?.dueOn.length ? "goal-due-error" : "goal-due-help"}
          class="w-48"
        />
        <p id="goal-due-help" class="text-xs text-muted-foreground">
          The chart marks the due date. The goal stays in force after that date.
        </p>
        {@render fieldError("goal-due-error", fieldErrors?.dueOn)}
      </div>

      <div class="space-y-2 rounded-xl border px-4 py-3" data-testid="goal-preview">
        <p class="text-xs text-muted-foreground">
          {figure ? measureName(figure) : draft.measure.label}, last {plural(draft.days, [
            "# day",
            "# days",
          ])}
        </p>
        {#if figureQuery?.error}
          <p class="text-sm" role="alert">
            {remoteErrorMessage(figureQuery.error, "Could not get the value now. Try again.")}
          </p>
        {:else if !figure}
          <Skeleton class="h-12 w-full" />
        {:else}
          {@const note = figureNote(figure)}
          {#if figure.value != null}
            {@const now = figureParts(
              {
                unit: figure.unit,
                glucose: figure.glucose,
                value: figure.value,
              },
              figure.value
            )}
            <p class="flex items-baseline gap-1">
              <span class="text-xl font-semibold tabular-nums" data-testid="goal-preview-value"
                >{now.value}</span
              >
              <span class="text-xs text-muted-foreground">{now.unit} now</span>
            </p>
          {/if}
          {#if note}
            <p class="text-xs text-pretty text-muted-foreground" data-testid="goal-preview-note">
              {note}
            </p>
          {/if}
          {#if pinned}
            <GoalPin goal={pinned} decorative />
            <p
              class="flex items-center gap-1.5 text-xs font-medium"
              data-testid="goal-preview-rule"
            >
              <CircleDashed class="size-2.5 shrink-0 stroke-3" aria-hidden="true" />
              {goalRule({
                unit: pinned.unit,
                glucose: pinned.glucose,
                comparison: pinned.comparison,
                value: pinned.value,
                dueOn: pinned.dueOn,
              })}
            </p>
          {/if}
        {/if}
      </div>
    </div>

    <SheetFooter class="border-t">
      {#if !isOwner}
        <p class="text-xs text-muted-foreground" data-testid="goal-proposal-note">
          An owner of this site must accept the goal before it is in force.
        </p>
      {:else if follows}
        <p class="text-xs text-muted-foreground" data-testid="goal-step-note">
          {setStepLine(follows)}
        </p>
      {/if}
      {#if failure}
        <p class="text-sm text-destructive" role="alert" data-testid="goal-save-error">{failure}</p>
      {/if}
      <div class="flex justify-end gap-2">
        <Button type="button" variant="ghost" onclick={oncancel}>Cancel</Button>
        <Button type="submit" disabled={busy || !isComplete(draft)}>
          {#if busy}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {/if}
          {action}
        </Button>
      </div>
    </SheetFooter>
  </form>
{/if}
