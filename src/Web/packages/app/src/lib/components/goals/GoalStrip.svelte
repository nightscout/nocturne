<!--
  Every goal in force in one ruled strip. Each cell is a tab of the page's tabs: it selects the goal the trajectory
  and the record show. More goals than one row holds are shared between rows that differ by one cell at most, so
  none is alone in a row on a wide page.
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

  /** The most cells a row holds. */
  const ROW = 4;
  const columns = $derived(Math.ceil(goals.length / Math.ceil(goals.length / ROW)));
</script>

<Card size="flush" class="overflow-hidden">
  <!-- A pixel less than its share, so rounding never pushes a row's last cell to the next row. -->
  <TabsList
    variant="strip"
    aria-label="Goals"
    style="--strip-cell: max(15rem, calc(100% / {columns} - 1px))"
  >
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
