<!--
  Every goal in force in one ruled strip. Each cell is a tab of the page's tabs: it selects the goal the trajectory
  and the record show.
-->
<script lang="ts">
  import type { GoalView } from "@nocturne/api-client";
  import { Card } from "#lib/components/ui/card/index.js";
  import { TabsList } from "#lib/components/ui/tabs/index.js";
  // The ui package's own trigger: the app's draws a painted underline, and a cell's selected mark is its top rule.
  import { TabsTrigger } from "@nocturne/ui/ui/tabs";
  import GoalSummary from "./GoalSummary.svelte";

  interface Props {
    goals: GoalView[];
  }

  const { goals }: Props = $props();
</script>

<Card size="flush" class="overflow-hidden">
  <TabsList variant="strip" aria-label="Goals">
    {#each goals as goal (goal.id)}
      <TabsTrigger
        value={goal.id}
        id="goal-tab-{goal.id}"
        data-testid="goal-cell"
        data-goal-state={goal.state}
      >
        <GoalSummary {goal} />
      </TabsTrigger>
    {/each}
  </TabsList>
</Card>
