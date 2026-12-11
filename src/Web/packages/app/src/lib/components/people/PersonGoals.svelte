<!--
  A person's goals in the person panel: each on its own bar with the goal as a pin, the figure, the distance to the goal
  and the change from the period before, all as the API states them. Facts only.
-->
<script lang="ts">
  import Lock from "@lucide/svelte/icons/lock";
  import {
    TenantOverviewGoalsState,
    type GoalView,
    type TenantOverviewGoals,
  } from "@nocturne/api-client";
  import GoalPin from "#lib/components/goals/GoalPin.svelte";
  import {
    changeLine,
    goalRule,
    measureName,
    measureValue,
    standing,
    uncheckableLine,
  } from "#lib/components/goals/goal-phrases.svelte.js";
  import GoalsCount from "./GoalsCount.svelte";
  import { allHistoryLimited } from "./person-goals.svelte.js";

  interface Props {
    /** Null when the reader may not read the person's reports. */
    goals: TenantOverviewGoals | undefined | null;
  }

  const { goals }: Props = $props();

  const list = $derived(goals?.goals ?? []);
  const limited = $derived(allHistoryLimited(list));

  /** The figure, where it stands against the goal, and how it moved. */
  function statement(goal: GoalView): string {
    const value = goal.progress?.value;
    const figure = value == null ? "" : `${measureValue(goal, value)}.`;
    return `${figure} ${standing(goal)} ${changeLine(goal)}`.replace(/\s+/g, " ").trim();
  }
</script>

<section class="space-y-3 p-4" data-testid="person-goals">
  <div class="flex items-baseline justify-between gap-2">
    <h3 class="text-sm font-semibold">Goals</h3>
    {#if goals && list.length > 0 && !limited}
      <GoalsCount {goals} spelled />
    {/if}
  </div>
  {#if !goals}
    <p class="flex items-center gap-1.5 text-sm text-muted-foreground">
      <Lock class="size-3.5 shrink-0" aria-hidden="true" />
      You do not have access to this person's reports.
    </p>
  {:else if list.length === 0}
    <p class="text-sm text-muted-foreground">
      {#if goals.state === TenantOverviewGoalsState.Failed}The goals did not load.{:else}None set{/if}
    </p>
  {:else}
    {#if limited}
      <p
        class="flex items-center gap-1.5 text-sm text-muted-foreground"
        data-testid="person-goals-limited"
      >
        <Lock class="size-3.5 shrink-0" aria-hidden="true" />
        {uncheckableLine(list[0])}
      </p>
    {:else if goals.state === TenantOverviewGoalsState.Pending}
      <p class="text-sm text-muted-foreground">Loading progress…</p>
    {:else if goals.state === TenantOverviewGoalsState.Failed}
      <p class="text-sm text-muted-foreground">The progress did not load.</p>
    {/if}
    <ul class="space-y-3">
      {#each list as goal (goal.id)}
        {@const reason = limited ? null : uncheckableLine(goal)}
        {@const stated = statement(goal)}
        <li class="space-y-1" data-testid="person-goal">
          <div class="flex items-baseline justify-between gap-3 text-xs">
            <span class="min-w-0 text-muted-foreground">{measureName(goal)}</span>
            <span class="shrink-0 font-medium">{goalRule(goal)}</span>
          </div>
          <GoalPin {goal} size="sm" />
          {#if reason}
            <p class="text-sm text-pretty text-muted-foreground" data-testid="person-goal-reason">
              {reason}
            </p>
          {:else if stated}
            <p class="text-sm text-pretty" data-testid="person-goal-statement">{stated}</p>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</section>
