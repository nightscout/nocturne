<script lang="ts">
  import type { ConnectorFoodEntry } from "#lib/api/index.js";
  import { nutrientLabel } from "./nutrient-labels.svelte";

  let { entries }: { entries: ConnectorFoodEntry[] } = $props();

  const amount = (value: number | null | undefined, unit: string | undefined) =>
    value == null
      ? "Unknown"
      : `${value.toLocaleString(undefined, { maximumFractionDigits: 1 })} ${unit}`;
</script>

<div class="space-y-2" data-testid="meal-connector-entries">
  <div class="text-sm font-medium">Logged foods ({entries.length})</div>
  <div class="grid gap-2 @xl:grid-cols-2 @4xl:grid-cols-3">
    {#each entries as entry (entry.id)}
      <div class="rounded-lg border bg-card p-3 text-sm">
        <div class="font-medium">{entry.foodName ?? entry.mealName}</div>
        {#if entry.servingDescription}
          <div class="text-muted-foreground">{entry.servingDescription}</div>
        {/if}
        <dl class="mt-2 grid grid-cols-[auto_auto] gap-x-4 gap-y-0.5 text-muted-foreground">
          <dt>Carbs</dt>
          <dd class="text-right tabular-nums">{amount(entry.carbs, "g")}</dd>
          <dt>Fat</dt>
          <dd class="text-right tabular-nums">{amount(entry.fat, "g")}</dd>
          <dt>Protein</dt>
          <dd class="text-right tabular-nums">{amount(entry.protein, "g")}</dd>
          <dt>Energy</dt>
          <dd class="text-right tabular-nums">{amount(entry.energy, "kJ")}</dd>
          {#each
            (entry.nutrients ?? []).filter(
              (n) => n.nutrient?.toLowerCase() !== "protein"
            ) as nutrient, index (index)
          }
            <dt>{nutrientLabel(nutrient.nutrient)}</dt>
            <dd class="text-right tabular-nums">{amount(nutrient.amount, nutrient.unit)}</dd>
          {/each}
        </dl>
      </div>
    {/each}
  </div>
</div>
