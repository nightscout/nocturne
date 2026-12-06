<script lang="ts">
  import { getFoodState } from './food-context';
  import FoodRow from './FoodRow.svelte';
  import FoodListHeader from './FoodListHeader.svelte';
  import InlineEditor from './InlineEditor.svelte';
  import type { Food } from '#lib/api/index.js';
  import { Button } from '#lib/components/ui/button/index.js';
  import { plural } from "#lib/utils/plural.js";

  const foodState = getFoodState();
  const PAGE_SIZE = 60;
  let shown = $state(PAGE_SIZE);
  const remaining = $derived(Math.max(0, foodState.filteredFoods.length - shown));

  function handleToggle(foodId: string | undefined) {
    if (!foodId) return;
    foodState.expandedId = foodState.expandedId === foodId ? null : foodId;
  }

  function handleSave(draft: Food) {
    return foodState.saveFood(draft);
  }
</script>

<FoodListHeader sort={foodState.sort} onsort={(s) => (foodState.sort = s)} />

<div>
  {#each foodState.filteredFoods.slice(0, shown) as food (food._id)}
    <FoodRow
      {food}
      expanded={foodState.expandedId === food._id}
      favorite={foodState.isFavorite(food._id)}
      ontoggle={() => handleToggle(food._id)}
      onfavorite={() => foodState.toggleFavorite(food._id)}
    />
    {#if foodState.expandedId === food._id}
      <InlineEditor
        {food}
        onsave={handleSave}
        oncancel={() => (foodState.expandedId = null)}
      />
    {/if}
  {/each}

  {#if remaining > 0}
    <div class="flex flex-col items-center gap-2 border-t border-border py-3.5 text-xs text-muted-foreground">
      <p>
        Showing {shown} of {plural(foodState.filteredFoods.length, [
          "# food",
          "# foods",
        ])}.
      </p>
      <Button variant="outline" size="sm" onclick={() => (shown += PAGE_SIZE)}>
        Show {Math.min(PAGE_SIZE, remaining)} more
      </Button>
    </div>
  {/if}
</div>
