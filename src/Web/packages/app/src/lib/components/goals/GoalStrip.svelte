<!--
  Every goal in force, and every proposal, in one ruled strip. Each cell is a tab of the page's tabs: it selects the
  goal the trajectory and the record show.
-->
<script lang="ts">
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import { GoalState, type GoalView } from "@nocturne/api-client";
  import { Card } from "#lib/components/ui/card/index.js";
  import { TabsList } from "#lib/components/ui/tabs/index.js";
  // The ui package's own trigger: the app's draws a painted underline, and a cell's selected mark is its top rule.
  import { TabsTrigger } from "@nocturne/ui/ui/tabs";
  import GoalPin from "./GoalPin.svelte";
  import {
    changeLine,
    figureParts,
    goalRule,
    isJudged,
    measureName,
    reachedLine,
    standing,
    uncheckableLine,
  } from "./goal-phrases.svelte.js";

  interface Props {
    goals: GoalView[];
  }

  const { goals }: Props = $props();

  /** What the cell states under the rule: why there is no progress, or where the figure stands. */
  function statement(goal: GoalView): string {
    const unchecked = uncheckableLine(goal);
    if (unchecked) return unchecked;
    if (goal.state === GoalState.Proposed) return "Not in force. An owner of this site must accept it.";
    return [reachedLine(goal), standing(goal), changeLine(goal)].filter(Boolean).join(" ");
  }
</script>

<Card size="flush" class="overflow-hidden">
  <TabsList variant="strip" aria-label="Goals">
    {#each goals as goal (goal.id)}
      {@const value = goal.progress?.value}
      <TabsTrigger
        value={goal.id}
        id="goal-tab-{goal.id}"
        data-testid="goal-cell"
        data-goal-state={goal.state}
      >
        <span class="text-xs text-muted-foreground">{measureName(goal)}</span>
        <span class="flex min-h-7 items-baseline gap-1">
          {#if value != null}
            {@const figure = figureParts(goal, value)}
            <span class="text-xl font-semibold tabular-nums" data-testid="goal-figure">{figure.value}</span>
            <span class="text-xs text-muted-foreground">{figure.unit}</span>
          {:else}
            <span class="text-xl font-semibold text-muted-foreground" aria-hidden="true">-</span>
          {/if}
        </span>
        <GoalPin {goal} decorative />
        <span class="flex items-center gap-1.5 text-xs font-medium">
          {#if isJudged(goal)}
            <span
              class="size-2.5 shrink-0 rounded-full border-2 border-foreground
                {goal.progress?.met ? 'bg-foreground' : 'bg-background'}"
              aria-hidden="true"
            ></span>
          {:else}
            <CircleDashed class="size-2.5 shrink-0 stroke-3" aria-hidden="true" />
          {/if}
          {goalRule(goal)}{goal.state === GoalState.Proposed ? ". Proposed" : ""}
        </span>
        <span class="text-xs text-pretty text-muted-foreground" data-testid="goal-standing">{statement(goal)}</span>
      </TabsTrigger>
    {/each}
  </TabsList>
</Card>
