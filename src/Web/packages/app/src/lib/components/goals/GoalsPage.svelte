<!--
  The person's goals: each proposal that waits for an answer, then every goal in force in one strip, and below it the
  selected goal's trajectory and record. Goals that ended, and proposals that were declined, are in a side sheet.
  Whether a goal is met, its distance and its change are the API's.
-->
<script lang="ts">
  import { fade } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { browser } from "$app/env";
  import { page } from "$app/state";
  import Target from "@lucide/svelte/icons/target";
  import History from "@lucide/svelte/icons/history";
  import { GoalState } from "@nocturne/api-client";
  import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
  import { getReportsToday } from "#lib/api/reports.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import GoalProposals from "./GoalProposals.svelte";
  import GoalRecord from "./GoalRecord.svelte";
  import GoalStrip from "./GoalStrip.svelte";
  import GoalTrajectory from "./GoalTrajectory.svelte";
  import { declinedLine, endedLine, goalRule, measureName, uncheckableLine } from "./goal-phrases.svelte.js";
  import { settled } from "./settled.js";

  const goalsQuery = getGoals();
  const todayQuery = getReportsToday();
  // The server waits for the goals, so its render holds the strip, or the error where the read failed. A query's
  // `current` is empty on the server, and reading it there is what gives the browser its first value.
  const [awaited, awaitedToday] = browser ? [] : await Promise.all([settled(goalsQuery), settled(todayQuery)]);
  const response = $derived(goalsQuery.current ?? awaited?.value);
  const failure = $derived(goalsQuery.error ?? awaited?.error);
  /** The person's calendar date, which says whether a due date has passed. Without it no goal says so. */
  const today = $derived(todayQuery.current ?? awaitedToday?.value);
  const goals = $derived(response?.goals ?? []);
  const viewerId = $derived(page.data.user?.subjectId);

  const inForce = $derived(goals.filter((g) => g.state === GoalState.Active));
  const proposals = $derived(goals.filter((g) => g.state === GoalState.Proposed));
  const declined = $derived(goals.filter((g) => g.state === GoalState.Declined));
  const ended = $derived(
    goals.filter(
      (g) => g.state !== GoalState.Active && g.state !== GoalState.Proposed && g.state !== GoalState.Declined
    )
  );

  let picked = $state("");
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
  const fadeIn = $derived({ duration: prefersReducedMotion.current ? 0 : 180 });
</script>

<div class="@container container mx-auto space-y-6 p-4 @md:p-6" data-testid="goals-page">
  <div class="flex flex-wrap items-center gap-x-3 gap-y-3">
    <div class="flex size-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Target class="size-6 text-primary" aria-hidden="true" />
    </div>
    <div class="min-w-48 flex-1">
      <h1 class="text-2xl font-bold">Goals</h1>
      <p class="text-sm text-muted-foreground">Each goal compares one measure with a value over a number of days.</p>
    </div>
    {#if ended.length + declined.length > 0}
      <Button variant="outline" onclick={() => (pastOpen = true)}>
        <History aria-hidden="true" />Past goals ({formatNumber(ended.length + declined.length)})
      </Button>
    {/if}
  </div>

  {#if failure && !response}
    <p class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm" role="alert" data-testid="goals-error">
      {remoteErrorMessage(failure, "Could not get the goals. Try again.")}
    </p>
  {:else if !response}
    <Skeleton class="h-36 w-full" />
  {:else}
    <GoalProposals {proposals} {viewerId} />

    {#if selectedGoal}
      <!-- Manual: the arrow keys move between the cells, and Enter or Space selects one. Each selection runs a report. -->
      <Tabs.Root value={selectedGoal.id} onValueChange={(id) => (picked = id)} activationMode="manual" class="gap-6">
        <GoalStrip goals={inForce} {today} />

        <Tabs.Content value={selectedGoal.id} class="grid gap-6 @5xl:grid-cols-[minmax(0,1fr)_20rem]">
          {#key selectedGoal.id}
            <Card class="min-w-0" data-testid="goal-trajectory-card">
              <div in:fade={fadeIn} class="contents">
                <CardHeader>
                  <CardTitle>
                    <h2 class="leading-snug text-balance">
                      {selectedGoal.label}, last {formatNumber(selectedGoal.days)} days, each week
                    </h2>
                  </CardTitle>
                  {#if !unchecked}
                    <CardDescription>
                      The line is the measured value. The dashed steps are the goal at each date.
                      {#if stepReached}The filled mark shows the date a step was reached.{/if}
                    </CardDescription>
                  {/if}
                </CardHeader>
                <CardContent>
                  {#if unchecked}
                    <p class="py-12 text-center text-sm text-muted-foreground" data-testid="goal-unchecked">{unchecked}</p>
                  {:else}
                    <GoalTrajectory goal={selectedGoal} />
                  {/if}
                </CardContent>
              </div>
            </Card>
            <Card>
              <div in:fade={fadeIn} class="contents">
                <CardHeader>
                  <CardTitle><h2>Record</h2></CardTitle>
                  <CardDescription>{goalRule(selectedGoal)}</CardDescription>
                </CardHeader>
                <CardContent><GoalRecord goals={chain} {viewerId} /></CardContent>
              </div>
            </Card>
          {/key}
        </Tabs.Content>
      </Tabs.Root>
    {:else}
      <Card variant="dashed" data-testid="goals-empty">
        <CardContent class="flex flex-col items-center gap-3 py-12 text-center">
          <h2 class="text-sm font-medium">{proposals.length > 0 ? "No goals in force" : "No goals"}</h2>
          <p class="max-w-prose text-sm text-muted-foreground">
            A goal that an owner of this site sets or accepts shows here.
          </p>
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
      <h3 class="border-y bg-muted/30 px-4 py-2 text-xs font-medium text-muted-foreground">Declined proposals</h3>
      <ul class="divide-y divide-border" data-testid="declined-proposals">
        {#each declined as goal (goal.id)}
          <li class="space-y-0.5 px-4 py-3">
            <p class="text-sm font-medium">{measureName(goal)}</p>
            <p class="text-xs text-muted-foreground">{goalRule(goal)}. {declinedLine(goal, viewerId)}</p>
          </li>
        {/each}
      </ul>
    {/if}
  </Sheet.Content>
</Sheet.Root>
