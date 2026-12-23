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
  const rows = $derived(Math.ceil(goals.length / ROW));
  /**
   * How many cells the row of the cell at `index` holds: the first rows take one of those left over
   * each.
   */
  function rowSize(index: number): number {
    const least = Math.floor(goals.length / rows);
    const longer = goals.length % rows;
    return index < longer * (least + 1) ? least + 1 : least;
  }
</script>

<Card size="flush" class="overflow-hidden">
  <TabsList variant="strip" aria-label="Goals">
    {#each goals as goal, index (goal.id)}
      <!-- A pixel less than its share, so rounding never pushes a row's last cell to the next row. -->
      <TabsTrigger
        value={goal.id}
        id="goal-tab-{goal.id}"
        data-testid="goal-cell"
        data-goal-state={goal.state}
        style="--strip-cell: max(15rem, calc(100% / {rowSize(index)} - 1px))"
      >
        <GoalSummary {goal} />
      </TabsTrigger>
    {/each}
  </TabsList>
</Card>
