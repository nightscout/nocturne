<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Utensils from "@lucide/svelte/icons/utensils";
  import type { ConnectorFoodEntry } from "#lib/api/index.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { time } from "#lib/utils/formatting.js";
  import ConnectorEntryNutrients from "./ConnectorEntryNutrients.svelte";

  interface Props {
    /** A logged food with unknown carbs or 0 g that is part of no meal. */
    food: ConnectorFoodEntry;
    mills: number;
    expanded: boolean;
    onToggle: () => void;
  }

  let { food, mills, expanded, onToggle }: Props = $props();

  const name = $derived(food.foodName || food.mealName || "Food entry");
  const details = $derived(
    [food.foodName ? food.mealName : "", food.servingDescription].filter((text) => !!text)
  );
</script>

<Table.Row class="cursor-pointer" data-state={expanded ? "open" : "closed"} onclick={onToggle}>
  <Table.Cell class="py-3">
    <Button
      variant="ghost"
      size="icon-xs"
      aria-label="Show the nutrients of {name}"
      aria-expanded={expanded}
      onclick={(e: MouseEvent) => {
        e.stopPropagation();
        onToggle();
      }}
    >
      {#if expanded}
        <ChevronDown class="h-4 w-4" />
      {:else}
        <ChevronRight class="h-4 w-4" />
      {/if}
    </Button>
  </Table.Cell>
  <Table.Cell class="py-3">
    <div class="text-lg font-semibold tabular-nums">
      {time(mills, { timeZone: reportTimeZone() })}
    </div>
  </Table.Cell>
  <Table.Cell class="py-3">
    <div class="flex items-center gap-2">
      <Utensils class="h-4 w-4 text-muted-foreground" />
      <div>
        <div class="font-medium">{name}</div>
        {#if details.length > 0}
          <div class="text-xs text-muted-foreground line-clamp-1">{details.join(" · ")}</div>
        {/if}
      </div>
    </div>
  </Table.Cell>
  <Table.Cell class="py-3 text-right">
    {#if food.carbs == null}
      <span class="text-muted-foreground">Carbs unknown</span>
    {:else}
      <span class="text-lg font-semibold tabular-nums">{food.carbs}g</span>
    {/if}
  </Table.Cell>
  <Table.Cell colspan={3} class="py-3"></Table.Cell>
</Table.Row>

{#if expanded}
  <Table.Row variant="detail">
    <Table.Cell colspan={7} class="py-4">
      <div class="px-4">
        <ConnectorEntryNutrients entries={[food]} />
      </div>
    </Table.Cell>
  </Table.Row>
{/if}
