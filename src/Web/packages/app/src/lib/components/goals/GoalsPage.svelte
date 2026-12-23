<!--
  The person's goals: each proposal that waits for an answer, then every goal in force in one strip, and below it the
  selected goal's trajectory and record. Goals that ended, and proposals that were declined, are in a side sheet.
  Whether a goal is met, its distance and its change are the API's, and so is who may set, propose, answer and retire.
-->
<script lang="ts">
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { replaceState } from "$app/navigation";
  import { page } from "$app/state";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Target from "@lucide/svelte/icons/target";
  import History from "@lucide/svelte/icons/history";
  import Plus from "@lucide/svelte/icons/plus";
  import { GoalState, GoalUncheckableReason, type GoalView } from "@nocturne/api-client";
  import { getGoals, retireGoal } from "#lib/api/generated/goals.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardAction,
    CardContent,
    CardDescription,
    CardFooter,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import GoalEditor from "./GoalEditor.svelte";
  import GoalProposalAnswer from "./GoalProposalAnswer.svelte";
  import GoalProposals from "./GoalProposals.svelte";
  import GoalRecord from "./GoalRecord.svelte";
  import GoalStrip from "./GoalStrip.svelte";
  import GoalTrajectory from "./GoalTrajectory.svelte";
  import type { GoalsFirstRead } from "./goals-first-read.js";
  import { GOAL_PARAM } from "./goal-link.js";
  import { cannotSetLine, goalRefusals, missingScopeLine } from "./goal-editor-phrases.svelte.js";
  import {
    declinedLine,
    endedLine,
    goalRule,
    measureName,
    trajectoryWindow,
    uncheckableLine,
  } from "./goal-phrases.svelte.js";

  interface Props {
    /** What the route's load read on the server, which says why the page does not await it. */
    first?: GoalsFirstRead;
  }

  const { first }: Props = $props();

  // A query's `current` is empty on the server, so its render takes what the load read (`first`).
  const goalsQuery = getGoals();
  const response = $derived(goalsQuery.current ?? first?.goals.value);
  const failure = $derived(goalsQuery.error ?? first?.goals.error);
  const goals = $derived(response?.goals ?? []);
  const viewerId = $derived(page.data.user?.subjectId);

  const inForce = $derived(goals.filter((g) => g.state === GoalState.Active));
  const proposals = $derived(goals.filter((g) => g.state === GoalState.Proposed));
  const declined = $derived(goals.filter((g) => g.state === GoalState.Declined));
  const ended = $derived(
    goals.filter(
      (g) =>
        g.state !== GoalState.Active &&
        g.state !== GoalState.Proposed &&
        g.state !== GoalState.Declined
    )
  );

  /**
   * The selected goal, by id: the address names it, so a goal opened from elsewhere is the one
   * shown.
   */
  let picked = $derived(page.url.searchParams.get(GOAL_PARAM) ?? "");
  let pastOpen = $state(false);

  const selectedGoal = $derived(inForce.find((g) => g.id === picked) ?? inForce[0]);
  const unchecked = $derived(selectedGoal ? uncheckableLine(selectedGoal) : null);
  /** The selected goal and each goal it follows that the reader was given, the newest first. */
  const chain = $derived.by(() => {
    if (!selectedGoal) return [];
    const followed = selectedGoal.steps
      .filter((step) => step.goalId !== selectedGoal.id)
      .map((step) => goals.find((goal) => goal.id === step.goalId))
      .filter((goal) => goal !== undefined);
    return [selectedGoal, ...followed.reverse()];
  });
  const stepReached = $derived(selectedGoal?.steps.some((step) => step.reachedAt) ?? false);
  const crossfade = $derived({ duration: prefersReducedMotion.current ? 0 : 180 });

  const canSet = $derived(response?.canSet ?? false);
  const canWrite = $derived(canSet || (response?.canPropose ?? false));
  const cannotSet = $derived(cannotSetLine(response?.cannotSet));
  /**
   * Why the reader cannot write the selected goal's next step: their access does not include the
   * goal's data.
   */
  const noNextStep = $derived(
    selectedGoal?.uncheckable === GoalUncheckableReason.MissingScope
      ? missingScopeLine(selectedGoal.missingScope ?? "")
      : null
  );

  let editorOpen = $state(false);
  /** The goal the editor writes the next step of; null for a new goal. */
  let following = $state<GoalView | null>(null);

  function openEditor(follows: GoalView | null) {
    following = follows;
    editorOpen = true;
  }

  /** The goal the confirmation asks about. */
  let retiring = $state<GoalView | null>(null);
  let retireBusy = $state(false);
  let retireFailure = $state<string | null>(null);

  /** The confirmation stays open, and busy, until the retire is done. */
  async function retire() {
    if (!retiring || retireBusy) return;
    retireBusy = true;
    retireFailure = null;
    try {
      await retireGoal(retiring.id);
      retiring = null;
    } catch (err) {
      retireFailure = describeSubmitError(
        err,
        "Could not retire the goal. Try again.",
        goalRefusals(true)
      );
    }
    retireBusy = false;
  }

  /** Selects a goal, and puts it in the address so the page can be opened on it again. */
  function pick(id: string) {
    picked = id;
    const url = new URL(page.url.href);
    url.searchParams.set(GOAL_PARAM, id);
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL with one param changed, already resolved
    replaceState(url, page.state);
  }

  /** Selects a goal a write put in force. */
  function select(goal: GoalView) {
    pick(goal.id);
  }
</script>

<div class="@container container mx-auto space-y-6 p-4 @md:p-6" data-testid="goals-page">
  <div class="flex flex-wrap items-center gap-x-3 gap-y-3">
    <div class="flex size-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Target class="size-6 text-primary" aria-hidden="true" />
    </div>
    <div class="min-w-48 flex-1">
      <h1 class="text-2xl font-bold">Goals</h1>
      <p class="text-sm text-muted-foreground">
        Each goal compares one measure with a value over a number of days.
      </p>
    </div>
    <div class="flex flex-wrap gap-2">
      {#if ended.length + declined.length > 0}
        <Button variant="outline" onclick={() => (pastOpen = true)}>
          <History aria-hidden="true" />Past goals ({formatNumber(ended.length + declined.length)})
        </Button>
      {/if}
      {#if canWrite}
        <Button onclick={() => openEditor(null)} data-testid="goal-add">
          <Plus aria-hidden="true" />
          {#if canSet}Add goal{:else}Propose goal{/if}
        </Button>
      {/if}
    </div>
    {#if cannotSet}
      <p class="basis-full text-end text-xs text-muted-foreground" data-testid="goal-cannot-set">
        {cannotSet}
      </p>
    {/if}
  </div>

  {#if failure && !response}
    <p
      class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm"
      role="alert"
      data-testid="goals-error"
    >
      {remoteErrorMessage(failure, "Could not get the goals. Try again.")}
    </p>
  {:else if !response}
    <Skeleton class="h-36 w-full" />
  {:else}
    {#snippet answer(proposal: GoalView)}
      <GoalProposalAnswer goal={proposal} onaccepted={select} />
    {/snippet}
    <GoalProposals {proposals} {viewerId} actions={canSet ? answer : undefined} />

    {#if selectedGoal}
      <!-- Manual: the arrow keys move between the cells, and Enter or Space selects one. Each selection runs a report. -->
      <Tabs.Root value={selectedGoal.id} onValueChange={pick} activationMode="manual" class="gap-6">
        <GoalStrip goals={inForce} />

        <Tabs.Content value={selectedGoal.id} class="grid grid-cols-[minmax(0,1fr)]">
          <!-- The old and the new goal share one grid cell, so one fades out while the other fades in. -->
          {#key selectedGoal.id}
            <div
              class="col-start-1 row-start-1 grid min-w-0 content-start gap-6 @5xl:grid-cols-[minmax(0,1fr)_20rem]"
              in:fade={crossfade}
              out:fade={crossfade}
            >
              <Card class="min-w-0" data-testid="goal-trajectory-card">
                <CardHeader>
                  <CardTitle>
                    <h2 class="leading-snug text-balance">{measureName(selectedGoal)}</h2>
                  </CardTitle>
                  <CardDescription class="col-start-1">
                    {trajectoryWindow(selectedGoal.days)}
                  </CardDescription>
                  {#if !unchecked}
                    <CardAction
                      class="col-start-1 row-span-1 row-start-3 justify-self-start @lg/card-header:col-start-2 @lg/card-header:row-span-2 @lg/card-header:row-start-1 @lg/card-header:justify-self-end"
                    >
                      <ul
                        class="flex flex-wrap gap-x-4 @lg/card-header:justify-end gap-y-1 text-xs text-muted-foreground"
                        aria-label="Key"
                        data-testid="goal-trajectory-key"
                      >
                        <li class="flex items-center gap-1.5">
                          <span
                            class="h-0.5 w-4 rounded-full bg-(--line)"
                            style:--line={
                              selectedGoal.color
                                ? `var(--${selectedGoal.color})`
                                : "var(--muted-foreground)"
                            }
                            aria-hidden="true"
                          ></span>
                          Measured
                        </li>
                        <li class="flex items-center gap-1.5">
                          <span
                            class="w-4 border-t-2 border-dashed border-foreground"
                            aria-hidden="true"
                          ></span>
                          Goal
                        </li>
                        {#if stepReached}
                          <li class="flex items-center gap-1.5">
                            <span
                              class="size-2 rounded-full bg-foreground"
                              aria-hidden="true"
                            ></span>
                            Step reached
                          </li>
                        {/if}
                      </ul>
                    </CardAction>
                  {/if}
                </CardHeader>
                <CardContent>
                  {#if unchecked}
                    <p
                      class="py-12 text-center text-sm text-muted-foreground"
                      data-testid="goal-unchecked"
                    >
                      {unchecked}
                    </p>
                  {:else}
                    <GoalTrajectory
                      goal={selectedGoal}
                      first={selectedGoal.id === first?.goalId ? first?.run : undefined}
                    />
                  {/if}
                </CardContent>
              </Card>
              <Card>
                <CardHeader>
                  <CardTitle><h2>Record</h2></CardTitle>
                </CardHeader>
                <CardContent><GoalRecord goals={chain} {viewerId} /></CardContent>
                {#if canWrite}
                  {@const goal = selectedGoal}
                  <CardFooter class="flex flex-wrap gap-2 border-t" data-testid="goal-actions">
                    <Button
                      variant="outline"
                      size="sm"
                      disabled={noNextStep !== null}
                      aria-describedby={noNextStep ? "goal-no-next-step" : undefined}
                      onclick={() => openEditor(goal)}
                    >
                      {#if canSet}Set the next step{:else}Propose the next step{/if}
                    </Button>
                    {#if canSet}
                      <Button
                        variant="ghost"
                        size="sm"
                        onclick={() => {
                          retireFailure = null;
                          retiring = goal;
                        }}
                      >
                        Retire goal
                      </Button>
                    {/if}
                    {#if noNextStep}
                      <p
                        id="goal-no-next-step"
                        class="basis-full text-xs text-pretty"
                        data-testid="goal-no-next-step"
                      >
                        {noNextStep}
                      </p>
                    {/if}
                  </CardFooter>
                {/if}
              </Card>
            </div>
          {/key}
        </Tabs.Content>
      </Tabs.Root>
    {:else}
      <Card variant="dashed" data-testid="goals-empty">
        <CardContent class="flex flex-col items-center gap-3 py-12 text-center">
          <h2 class="text-sm font-medium">
            {proposals.length > 0 ? "No goals in force" : "No goals"}
          </h2>
          <p class="max-w-prose text-sm text-muted-foreground">
            A goal that an owner of this site sets or accepts shows here.
          </p>
          {#if canWrite}
            <Button onclick={() => openEditor(null)} data-testid="goal-add-empty">
              {#if canSet}Add goal{:else}Propose goal{/if}
            </Button>
          {/if}
        </CardContent>
      </Card>
    {/if}
  {/if}
</div>

<Sheet.Root bind:open={pastOpen}>
  <Sheet.Content side="right" class="w-full gap-0 overflow-y-auto sm:max-w-md">
    <Sheet.Header class="border-b">
      <Sheet.Title>Past goals</Sheet.Title>
      <Sheet.Description>Goals that ended, and proposals that were declined.</Sheet.Description>
    </Sheet.Header>
    {#if ended.length > 0}
      <ul class="divide-y divide-border" data-testid="past-goals">
        {#each ended as goal (goal.id)}
          <li class="space-y-0.5 px-4 py-3">
            <p class="text-sm font-medium">{measureName(goal)}</p>
            <p class="text-xs text-muted-foreground">{goalRule(goal)}. {endedLine(goal)}</p>
          </li>
        {/each}
      </ul>
    {/if}
    {#if declined.length > 0}
      <h3 class="border-y bg-muted/30 px-4 py-2 text-xs font-medium text-muted-foreground">
        Declined proposals
      </h3>
      <ul class="divide-y divide-border" data-testid="declined-proposals">
        {#each declined as goal (goal.id)}
          <li class="space-y-0.5 px-4 py-3">
            <p class="text-sm font-medium">{measureName(goal)}</p>
            <p class="text-xs text-muted-foreground">
              {goalRule(goal)}. {declinedLine(goal, viewerId)}
            </p>
            <details class="group pt-1">
              <summary
                class="flex w-fit cursor-pointer list-none items-center gap-1 rounded-sm text-xs text-muted-foreground outline-none focus-visible:ring-3 focus-visible:ring-ring/50 [&::-webkit-details-marker]:hidden"
              >
                <ChevronRight
                  class="size-3.5 shrink-0 transition-transform group-open:rotate-90 motion-reduce:transition-none"
                  aria-hidden="true"
                />
                Record
              </summary>
              <div class="pt-2"><GoalRecord goals={[goal]} {viewerId} /></div>
            </details>
          </li>
        {/each}
      </ul>
    {/if}
  </Sheet.Content>
</Sheet.Root>

{#if canWrite}
  <GoalEditor bind:open={editorOpen} isOwner={canSet} follows={following} onsaved={select} />
{/if}

<ConfirmDialog
  open={retiring !== null}
  onOpenChange={(open) => {
    if (!open && !retireBusy) retiring = null;
  }}
  title="Retire this goal?"
  confirmLabel="Retire goal"
  busy={retireBusy}
  onConfirm={retire}
>
  {#snippet description()}
    {#if retiring}
      {measureName(retiring)}: {goalRule(retiring)}. The goal moves to Past goals. Its record stays.
    {/if}
  {/snippet}
  {#if retireFailure}
    <p class="text-sm text-destructive" role="alert">{retireFailure}</p>
  {/if}
</ConfirmDialog>
