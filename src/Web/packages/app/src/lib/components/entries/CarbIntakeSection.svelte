<script lang="ts">
  import type { CarbIntake, CarbIntakeFoodRequest } from "#lib/api/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Apple from "@lucide/svelte/icons/apple";
  import X from "@lucide/svelte/icons/x";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import FoodBreakdown from "./FoodBreakdown.svelte";
  import { TreatmentFoodSelectorDialog } from "#lib/components/treatments/index.js";

  export interface PendingFood {
    request: CarbIntakeFoodRequest;
    displayName: string;
    displayCarbs: number;
  }

  interface Props {
    carbIntake: Partial<CarbIntake>;
    /** Set when editing an existing CarbIntake — enables food breakdown */
    carbIntakeId?: string;
    /** Pending foods to add when creating a new carb intake */
    pendingFoods?: PendingFood[];
    onRemove?: () => void;
  }

  let {
    carbIntake = $bindable(),
    carbIntakeId,
    pendingFoods = $bindable([]),
    onRemove,
  }: Props = $props();

  let showAddFood = $state(false);

  /** Without the noise of adding fractions: 0.1 + 0.2. */
  const tenths = (grams: number) => Math.round(grams * 10) / 10;

  const pendingTotalCarbs = $derived(
    tenths(pendingFoods.reduce((sum, f) => sum + f.displayCarbs, 0))
  );

  const unspecifiedCarbs = $derived(
    tenths(Math.max(0, (carbIntake.carbs ?? 0) - pendingTotalCarbs))
  );

  function handleAddPendingFood(
    request: CarbIntakeFoodRequest,
    displayName: string,
    displayCarbs: number
  ) {
    pendingFoods = [...pendingFoods, { request, displayName, displayCarbs }];
    showAddFood = false;
  }

  function removePendingFood(index: number) {
    pendingFoods = pendingFoods.filter((_, i) => i !== index);
  }
</script>

<div class="space-y-3">
  <div class="flex items-center justify-between">
    <div class="flex items-center gap-2 text-sm font-medium">
      <Apple class="h-4 w-4 text-entry-carbs" />
      Carb intake
    </div>
    {#if onRemove}
      <Button variant="ghost" size="icon-xs" aria-label="Remove carbs" onclick={onRemove}>
        <X class="h-3.5 w-3.5" />
      </Button>
    {/if}
  </div>

  <div class="space-y-1.5">
    <Label for="carb-carbs{carbIntakeId ?? ''}">Carbs (g)</Label>
    <Input
      id="carb-carbs{carbIntakeId ?? ''}"
      type="number"
      step="1"
      min="0"
      bind:value={carbIntake.carbs}
      placeholder="0"
    />
  </div>

  {#if carbIntakeId}
    <FoodBreakdown {carbIntakeId} totalCarbs={carbIntake.carbs ?? 0} />
  {:else}
    <!-- Pending foods for new carb intakes -->
    <div class="rounded-lg border p-4 space-y-3">
      <div class="space-y-1">
        <div class="text-sm font-semibold">Foods</div>
        <div class="text-xs text-muted-foreground">Link foods to this carb intake.</div>
      </div>

      {#if pendingFoods.length === 0}
        <Button
          type="button"
          variant="dashed"
          size="lg"
          onclick={() => (showAddFood = true)}
          class="w-full"
        >
          <Plus class="mr-1.5 h-4 w-4" />
          Add a food to this carb entry
        </Button>
      {:else}
        <div class="space-y-2">
          {#each pendingFoods as food, index (index)}
            <div class="flex items-center justify-between rounded-md border p-3">
              <div class="space-y-0.5">
                <div class="text-sm font-medium">{food.displayName}</div>
                <div class="text-xs text-muted-foreground">{food.displayCarbs}g carbs</div>
              </div>
              <Button
                type="button"
                variant="ghost-destructive"
                size="icon-xs"
                aria-label="Remove {food.displayName}"
                onclick={() => removePendingFood(index)}
              >
                <Trash2 class="h-4 w-4" />
              </Button>
            </div>
          {/each}
        </div>

        {#if (carbIntake.carbs ?? 0) > 0}
          <div class="flex flex-wrap gap-2 text-xs">
            <Badge variant="secondary">Attributed {pendingTotalCarbs}g</Badge>
            <Badge variant="outline">Unspecified {unspecifiedCarbs}g</Badge>
          </div>
        {/if}

        <Button
          type="button"
          variant="dashed"
          size="lg"
          onclick={() => (showAddFood = true)}
          class="w-full"
        >
          <Plus class="mr-1.5 h-4 w-4" />
          Add food
        </Button>
      {/if}
    </div>

    <TreatmentFoodSelectorDialog
      bind:open={showAddFood}
      onOpenChange={(value) => (showAddFood = value)}
      onSubmit={handleAddPendingFood}
      totalCarbs={carbIntake.carbs ?? 0}
      {unspecifiedCarbs}
    />
  {/if}
</div>
