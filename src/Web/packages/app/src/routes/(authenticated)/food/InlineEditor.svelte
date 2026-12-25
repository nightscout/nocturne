<script lang="ts">
  import type { Food } from "#lib/api/index.js";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Check from "@lucide/svelte/icons/check";
  import { getFoodState } from "./food-context.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { FoodFields } from "#lib/components/food/index.js";
  import { useToastSubmission } from "#lib/forms/index.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    food: Food;
    onsave: (draft: Food) => Promise<unknown>;
    oncancel: () => void;
  }

  const { food, onsave, oncancel }: Props = $props();
  const foodState = getFoodState();

  // Intentionally capture initial food value - draft is the local editing copy
  let draft = $state<Food>({ ...food });
  let confirming = $state(false);
  let attributionCount = $state(0);
  const saving = useToastSubmission("Failed to update food");
  const deleting = useToastSubmission("Failed to delete food");
  const busy = $derived(saving.busy || deleting.busy);

  async function handleDeleteClick() {
    if (!food._id) return;
    confirming = true;
    attributionCount = await foodState.getAttributionCount(food._id);
  }

  async function confirmDelete() {
    const foodId = food._id;
    if (!foodId) return;
    await deleting.run(() => foodState.deleteFood(foodId, "clear"));
  }

  /** Enter saves, after the browser's required-field checks. */
  function handleSubmit(e: SubmitEvent) {
    e.preventDefault();
    void saving.run(() => onsave(draft));
  }
</script>

<form class="border-y border-border bg-background/60 px-4 py-4" onsubmit={handleSubmit}>
  <!-- Delete confirmation bar -->
  {#if confirming}
    <div
      class="mb-4 flex flex-wrap items-center gap-3 rounded-lg border border-destructive/30 bg-destructive/15 px-4 py-3"
    >
      <Trash2 size={16} class="shrink-0 text-destructive" />
      <span class="min-w-0 grow basis-40 text-sm">
        Delete <strong>{food.name}</strong>?
        {#if attributionCount > 0}
          <span class="ml-1 text-muted-foreground">
            {plural(attributionCount, ["Used in # treatment.", "Used in # treatments."])}
          </span>
        {/if}
      </span>
      <div class="ml-auto flex items-center gap-2">
        <Button
          variant="ghost"
          size="sm"
          disabled={busy}
          onclick={() => {
            confirming = false;
          }}
        >
          Cancel
        </Button>
        <Button variant="destructive" size="sm" disabled={busy} onclick={confirmDelete}>
          <Trash2 class="h-3 w-3" /> Delete
        </Button>
      </div>
    </div>
  {/if}

  <FoodFields bind:draft categories={foodState.categoryMap}>
    {#snippet actions()}
      <Button variant="ghost-destructive" size="sm" disabled={busy} onclick={handleDeleteClick}>
        <Trash2 class="h-3.5 w-3.5" /> Delete
      </Button>
      <Button variant="outline" size="sm" onclick={oncancel}>Cancel</Button>
      <Button type="submit" size="sm" disabled={busy}>
        <Check class="h-3.5 w-3.5" /> Save changes
      </Button>
    {/snippet}
  </FoodFields>
</form>
