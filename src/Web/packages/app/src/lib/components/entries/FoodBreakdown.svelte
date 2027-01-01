<script lang="ts">
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { toast } from "svelte-sonner";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Plus from "@lucide/svelte/icons/plus";
  import {
    type TreatmentFood,
    type TreatmentFoodBreakdown,
    type CarbIntakeFoodRequest,
  } from "#lib/api/index.js";
  import {
    addCarbIntakeFood,
    getCarbIntakeFoods as getCarbIntakeFoodBreakdown,
    deleteCarbIntakeFood,
  } from "#lib/api/generated/nutritions.generated.remote.js";
  import {
    TreatmentFoodSelectorDialog,
    TreatmentFoodEntryEditDialog,
    CarbBreakdownBar,
    FoodEntryDetails,
  } from "#lib/components/treatments/index.js";
  import { fresh } from "#lib/api/fresh-query.js";

  interface Props {
    carbIntakeId?: string;
    /** Total carbs from the carb intake record */
    totalCarbs?: number;
  }

  let { carbIntakeId, totalCarbs = 0 }: Props = $props();

  let breakdown = $state<TreatmentFoodBreakdown | null>(null);
  let isLoading = $state(false);
  let loadError = $state<string | null>(null);
  let showAddFood = $state(false);
  let showEdit = $state(false);

  let editEntry = $state<TreatmentFood | null>(null);

  $effect(() => {
    if (!carbIntakeId) {
      breakdown = null;
      return;
    }
    // Deferred so this effect does not track what the load reads.
    const id = carbIntakeId;
    queueMicrotask(() => loadBreakdown(id));
  });

  async function loadBreakdown(id: string) {
    isLoading = true;
    loadError = null;
    try {
      breakdown = await fresh(getCarbIntakeFoodBreakdown(id));
    } catch (err) {
      console.error("Failed to load food breakdown:", err);
      loadError = remoteErrorMessage(err, "Could not load food breakdown.");
    } finally {
      isLoading = false;
    }
  }

  async function handleAddFood(request: CarbIntakeFoodRequest) {
    if (!carbIntakeId) return;
    try {
      const updated = await addCarbIntakeFood({ id: carbIntakeId, request });
      breakdown = updated;
      showAddFood = false;
    } catch (err) {
      console.error("Failed to add food entry:", err);
      toast.error(describeSubmitError(err, "Failed to add food"));
    }
  }

  function openEdit(entry: TreatmentFood) {
    editEntry = entry;
    showEdit = true;
  }

  async function handleDelete(entry: TreatmentFood) {
    if (!carbIntakeId || !entry.id) return;
    try {
      await deleteCarbIntakeFood({
        id: carbIntakeId,
        foodEntryId: entry.id!,
      });
      await loadBreakdown(carbIntakeId);
    } catch (err) {
      console.error("Failed to delete food entry:", err);
      toast.error(describeSubmitError(err, "Failed to delete food"));
    }
  }

  async function handleEditSaved() {
    if (carbIntakeId) {
      await loadBreakdown(carbIntakeId);
    }
  }

  const remainingCarbs = $derived.by(() => {
    if (!breakdown) return totalCarbs;
    const otherAttributedCarbs =
      breakdown.foods
        ?.filter((f) => f.id !== editEntry?.id)
        .reduce((sum, f) => sum + (f.carbs ?? 0), 0) ?? 0;
    return Math.round((totalCarbs - otherAttributedCarbs) * 10) / 10;
  });
</script>

<div class="rounded-lg border p-4 space-y-4">
  <div class="space-y-1">
    <div class="text-sm font-semibold">Food breakdown</div>
    <div class="text-xs text-muted-foreground">
      Add foods to match carbs when it helps. Partial attribution is fine.
    </div>
  </div>

  {#if isLoading}
    <div class="text-sm text-muted-foreground">Loading breakdown...</div>
  {:else if loadError}
    <div class="text-sm text-destructive">{loadError}</div>
  {:else if breakdown}
    {@const foodCount = breakdown.foods?.length ?? 0}
    {@const hasUnattributed = (breakdown.unspecifiedCarbs ?? 0) > 0}
    <div class="space-y-3">
      {#if totalCarbs > 0}
        <div class="flex items-center justify-between rounded-md bg-muted/50 px-3 py-2">
          <span class="text-sm font-medium">Total carbs</span>
          <span class="text-lg font-bold tabular-nums">{totalCarbs}g</span>
        </div>
      {/if}

      {#if totalCarbs > 0 && (foodCount > 1 || (foodCount >= 1 && hasUnattributed))}
        <CarbBreakdownBar {totalCarbs} foods={breakdown.foods ?? []} seedKey={carbIntakeId} />
      {/if}

      <div class="flex flex-wrap gap-2 text-xs">
        <Badge variant="secondary">Attributed {breakdown.attributedCarbs}g</Badge>
        {#if (breakdown.excessCarbs ?? 0) === 0}
          <Badge variant="outline">Unspecified {breakdown.unspecifiedCarbs}g</Badge>
        {/if}
      </div>
      {#if (breakdown.excessCarbs ?? 0) > 0}
        <p class="text-sm">The foods are {breakdown.excessCarbs}g more than the entry.</p>
      {/if}

      {#if !breakdown.foods || breakdown.foods.length === 0}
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
          {#each breakdown.foods as entry (entry.id)}
            {@const name = entry.foodName ?? entry.note ?? "Other"}
            <div class="flex flex-wrap items-start gap-x-2 gap-y-1 rounded-md border p-3">
              <div class="min-w-0 grow basis-40 space-y-1">
                <div class="font-medium">
                  {name}
                </div>
                <FoodEntryDetails food={entry} class="text-xs text-muted-foreground" />
              </div>
              <div class="ml-auto flex items-center gap-1">
                <Button
                  type="button"
                  variant="ghost"
                  size="icon"
                  aria-label="Edit {name}"
                  onclick={() => openEdit(entry)}
                >
                  <Pencil class="h-4 w-4" />
                </Button>
                <Button
                  type="button"
                  variant="ghost-destructive"
                  size="icon"
                  aria-label="Delete {name}"
                  onclick={() => handleDelete(entry)}
                >
                  <Trash2 class="h-4 w-4" />
                </Button>
              </div>
            </div>
          {/each}
        </div>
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
  {/if}
</div>

<TreatmentFoodSelectorDialog
  bind:open={showAddFood}
  onOpenChange={(value) => (showAddFood = value)}
  onSubmit={handleAddFood}
  {totalCarbs}
  unspecifiedCarbs={breakdown?.unspecifiedCarbs ?? totalCarbs}
/>

<TreatmentFoodEntryEditDialog
  bind:open={showEdit}
  onOpenChange={(value) => {
    showEdit = value;
    if (!value) editEntry = null;
  }}
  entry={editEntry}
  {carbIntakeId}
  {totalCarbs}
  {remainingCarbs}
  onSave={handleEditSaved}
/>
