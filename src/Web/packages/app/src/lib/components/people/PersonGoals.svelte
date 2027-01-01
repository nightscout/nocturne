<!--
  A person's goals in the person panel, each as its summary (GoalSummary): the figure on its bar with the goal as a pin,
  the terms, and the status, all as the API states them. Facts only. Each goal opens on the person's own Goals page.
-->
<script lang="ts">
  import Lock from "@lucide/svelte/icons/lock";
  import { TenantOverviewGoalsState, type TenantOverviewGoals } from "@nocturne/api-client";
  import GoalSummary from "#lib/components/goals/GoalSummary.svelte";
  import { siteGoalHref } from "#lib/components/goals/goal-link.js";
  import { uncheckableLine } from "#lib/components/goals/goal-phrases.svelte.js";
  import GoalsCount from "./GoalsCount.svelte";
  import { allHistoryLimited } from "./person-goals.svelte.js";

  interface Props {
    /** Null when the reader may not read the person's reports. */
    goals: TenantOverviewGoals | undefined | null;
    /** The person's site (`personHref`); each goal links to it where there is one. */
    siteHref?: string | null;
  }

  const { goals, siteHref = null }: Props = $props();

  const list = $derived(goals?.goals ?? []);
  const limited = $derived(allHistoryLimited(list));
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
      {#if goals.state === TenantOverviewGoalsState.Failed}
        The goals did not load.
      {:else}
        None set
      {/if}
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
    <ul class="-mx-2 space-y-1">
      {#each list as goal (goal.id)}
        <li data-testid="person-goal">
          {#if siteHref}
            <!-- eslint-disable svelte/no-navigation-without-resolve -- an absolute cross-subdomain URL, not an app route -->
            <a
              href={siteGoalHref(siteHref, goal.id)}
              class="block rounded-md p-2 focus-visible:outline-hidden hover:bg-accent/50 focus-visible:ring-3 focus-visible:ring-ring"
              data-testid="person-goal-link"
            >
              <GoalSummary {goal} size="sm" showStatus={!limited} />
            </a>
            <!-- eslint-enable svelte/no-navigation-without-resolve -->
          {:else}
            <div class="p-2"><GoalSummary {goal} size="sm" showStatus={!limited} /></div>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</section>
