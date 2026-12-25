<script lang="ts">
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Scale from "@lucide/svelte/icons/scale";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { CarbIntakeFoodInputMode, type TreatmentFood, type Food } from "#lib/api/index.js";
  import { updateCarbIntakeFood } from "#lib/api/generated/nutritions.generated.remote.js";
  import {
    getFood as getFoodById,
    getFoods as getAllFoods,
  } from "#lib/api/generated/foods.generated.remote.js";
  import { toast } from "svelte-sonner";
  import { FormError, toastSaved, useToastSubmission } from "#lib/forms/index.js";
  import { missingFoodAmount, holdReasons } from "#lib/components/entries/held-save.svelte.js";
  import {
    numberFields,
    typedNumber,
    type NumberFields,
  } from "#lib/components/entries/number-fields.js";
  import {
    AddFoodDialog,
    foodCategoryMap,
    type FoodCategoryMap,
  } from "#lib/components/food/index.js";

  interface Props {
    /** Whether the dialog is open */
    open: boolean;
    /** Callback when open state changes */
    onOpenChange: (open: boolean) => void;
    /** The treatment food entry to edit */
    entry: TreatmentFood | null;
    /** The treatment ID */
    carbIntakeId: string | undefined;
    /** Total carbs from the treatment */
    totalCarbs?: number;
    /** Remaining unspecified carbs (excluding this entry) */
    remainingCarbs?: number;
    /** Callback when entry is updated */
    onSave?: () => void;
  }

  let {
    open = $bindable(),
    onOpenChange,
    entry,
    carbIntakeId,
    totalCarbs = 0,
    remainingCarbs = 0,
    onSave,
  }: Props = $props();

  // Edit form state
  let editPortions = $state<number | null>(1);
  /** Null while the carbs of the entry are unknown and nobody has given any, or the field is empty. */
  let editCarbs = $state<number | null>(0);
  let editOffset = $state<number | null>(0);
  let editNote = $state("");

  /** The field that gives the amount of the food, or null while the amount is as stored. */
  let lastEditedField = $state<"portions" | "carbs" | null>(null);

  // Edit food dialog state
  let showEditFoodDialog = $state(false);
  let foodToEdit = $state<Food | null>(null);
  let isLoadingFood = $state(false);
  let categories = $state<FoodCategoryMap>({});

  const submission = useToastSubmission("Failed to update food entry");

  // Initialize form when entry changes
  $effect(() => {
    if (entry && open) {
      editPortions = entry.portions ?? 1;
      editCarbs = entry.carbsUnknown ? null : (entry.carbs ?? 0);
      editOffset = entry.timeOffsetMinutes ?? 0;
      editNote = entry.note ?? "";
      lastEditedField = null;
    }
  });

  // Computed carbs per portion for the current entry
  const carbsPerPortion = $derived(entry?.carbsPerPortion ?? 0);

  // Check if this is an "Other" entry (no foodId)
  const isOtherEntry = $derived(entry && !entry.foodId);

  // Calculate actual unattributed carbs (remainingCarbs includes space for current entry)
  // So actual unattributed = remainingCarbs - current entry's carbs
  const actualUnattributed = $derived(
    Math.max(0, Math.round((remainingCarbs - (entry?.carbs ?? 0)) * 10) / 10)
  );

  /** The server keeps the food, portions and carbs of the entry when it is sent none of them. */
  const keepsAmount = $derived(lastEditedField === null);

  // Derived input mode value
  const inputMode = $derived(
    keepsAmount
      ? undefined
      : isOtherEntry
        ? CarbIntakeFoodInputMode.Carbs
        : lastEditedField === "portions"
          ? CarbIntakeFoodInputMode.Portions
          : CarbIntakeFoodInputMode.Carbs
  );

  // Derived: which value to submit for portions/carbs based on input mode and entry type
  const submitPortions = $derived(
    !keepsAmount && !isOtherEntry && lastEditedField === "portions"
      ? (editPortions ?? undefined)
      : undefined
  );
  const submitCarbs = $derived(
    !keepsAmount && (isOtherEntry || lastEditedField === "carbs")
      ? (editCarbs ?? undefined)
      : undefined
  );

  let fieldState = $state<NumberFields>();
  const heldReasons = $derived(
    holdReasons(
      fieldState,
      keepsAmount
        ? undefined
        : missingFoodAmount(
            inputMode === CarbIntakeFoodInputMode.Portions ? editPortions : editCarbs
          )
    )
  );

  /** Whether an entry with these carbs keeps its unknown ones, so that empty fields hold no save. */
  const staysUnknown = (carbs: number | null) => carbs === null && entry?.carbsUnknown === true;

  // Handle portions input change - recalculate carbs
  function handlePortionsChange(value: number | null) {
    editPortions = value;
    if (carbsPerPortion > 0) {
      editCarbs = value === null ? null : Math.round(value * carbsPerPortion * 10) / 10;
    }
    lastEditedField = staysUnknown(editCarbs) ? null : "portions";
  }

  // Handle carbs input change - recalculate portions
  function handleCarbsChange(value: number | null) {
    editCarbs = value;
    lastEditedField = staysUnknown(value) ? null : "carbs";
    if (staysUnknown(value)) return;
    if (carbsPerPortion > 0) {
      editPortions = value === null ? null : Math.round((value / carbsPerPortion) * 100) / 100;
    }
  }

  // Scale food to fill remaining unattributed carbs
  function scaleToFit() {
    if (remainingCarbs > 0) {
      handleCarbsChange(Math.round(remainingCarbs * 10) / 10);
    }
  }

  // Open the edit food dialog
  async function openEditFood() {
    if (!entry?.foodId) return;

    isLoadingFood = true;
    try {
      // Fetch the food and categories in parallel
      const [food, allFoods] = await Promise.all([
        getFoodById(entry.foodId!),
        getAllFoods(undefined),
      ]);

      foodToEdit = food;

      categories = foodCategoryMap(allFoods);

      showEditFoodDialog = true;
    } catch (err) {
      console.error("Failed to load food for editing:", err);
      toast.error(remoteErrorMessage(err, "Failed to load food"));
    } finally {
      isLoadingFood = false;
    }
  }

  // Handle food saved - update the carbs per portion if changed
  function handleFoodSaved(updatedFood: Food) {
    // Update the local carbsPerPortion calculation based on new food data
    if (
      updatedFood.carbs !== undefined &&
      !staysUnknown(editCarbs) &&
      (!keepsAmount || updatedFood.carbs !== carbsPerPortion)
    ) {
      lastEditedField = "portions";
      // Recalculate carbs based on current portions
      const newCarbsPerPortion = updatedFood.carbs;
      editCarbs =
        editPortions === null ? null : Math.round(editPortions * newCarbsPerPortion * 10) / 10;
    }
    // Trigger a refresh of the parent data
    onSave?.();
  }

  function resetAndClose() {
    editPortions = 1;
    editCarbs = 0;
    editOffset = 0;
    editNote = "";
    lastEditedField = null;
    open = false;
    onOpenChange(false);
  }

  async function handleSubmit(event: SubmitEvent) {
    event.preventDefault();
    const foodEntryId = entry?.id;
    if (!carbIntakeId || !foodEntryId || heldReasons.length > 0) return;

    await submission.run(async () => {
      await updateCarbIntakeFood({
        id: carbIntakeId,
        foodEntryId,
        request: {
          foodId: keepsAmount ? null : (entry?.foodId ?? null),
          portions: submitPortions,
          carbs: submitCarbs,
          timeOffsetMinutes: editOffset ?? 0,
          note: editNote.trim() || null,
          inputMode,
        },
      });

      toastSaved("Food entry updated");
      onSave?.();
      resetAndClose();
    });
  }
</script>

<Dialog.Root bind:open onOpenChange={(value) => !value && resetAndClose()}>
  <Dialog.Content class="max-w-md">
    <Dialog.Header>
      <Dialog.Title>Edit food entry</Dialog.Title>
    </Dialog.Header>

    <form
      class="@container space-y-4"
      onsubmit={handleSubmit}
      novalidate
      {@attach numberFields((fields) => (fieldState = fields))}
    >
      {#if entry}
        <!-- Show carbs context -->
        {#if totalCarbs > 0}
          <div class="space-y-1">
            <div class="flex items-center justify-between rounded-md bg-muted/50 px-3 py-2 text-sm">
              <span>Carb intake total</span>
              <span class="font-semibold tabular-nums">{totalCarbs}g</span>
            </div>
            {#if actualUnattributed > 0}
              <div
                class="flex items-center justify-between px-3 py-1 text-xs text-muted-foreground"
              >
                <span>Remaining to attribute</span>
                <span class="tabular-nums">{actualUnattributed}g</span>
              </div>
            {/if}
          </div>
        {/if}

        <div class="flex items-center justify-between rounded-md border p-3 text-sm">
          <div>
            <div class="font-medium">{entry.foodName ?? entry.note ?? "Other"}</div>
            {#if entry.foodId && carbsPerPortion > 0}
              <div class="text-xs text-muted-foreground">{carbsPerPortion}g carbs per portion</div>
            {/if}
          </div>
          {#if entry.foodId}
            <Button
              type="button"
              variant="ghost"
              size="icon-sm"
              onclick={openEditFood}
              disabled={isLoadingFood}
              title="Edit food"
            >
              <Pencil class="h-4 w-4" />
            </Button>
          {/if}
        </div>

        <div class="grid gap-4 @lg:grid-cols-2">
          {#if !isOtherEntry}
            <div class="space-y-2">
              <Label for="edit-portions">Portions</Label>
              <Input
                id="edit-portions"
                type="number"
                step="0.1"
                min="0"
                value={editPortions}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                  handlePortionsChange(typedNumber(e.currentTarget))
                }
              />
            </div>
          {/if}
          <div class="space-y-2">
            <Label for="edit-carbs">Carbs (g)</Label>
            <Input
              id="edit-carbs"
              type="number"
              step="0.1"
              min="0"
              value={editCarbs}
              oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                handleCarbsChange(typedNumber(e.currentTarget))
              }
            />
            {#if entry.carbsUnknown}
              <p class="text-xs text-muted-foreground">
                The carbs of this food are unknown. Leave the field empty to keep them unknown.
              </p>
            {/if}
          </div>
        </div>

        <!-- Scale to fit button -->
        {#if !isOtherEntry && remainingCarbs > 0 && carbsPerPortion > 0}
          <Button type="button" variant="outline" size="sm" class="w-full" onclick={scaleToFit}>
            <Scale class="mr-2 h-4 w-4" />
            {(editCarbs ?? 0) > remainingCarbs ? "Scale down" : "Scale"} to fill remaining
            {remainingCarbs}g
          </Button>
        {/if}

        <div class="grid gap-4 @lg:grid-cols-2">
          <div class="space-y-2">
            <Label for="edit-offset">Time offset (min)</Label>
            <Input id="edit-offset" type="number" data-whole step="1" bind:value={editOffset} />
          </div>
          <div class="space-y-2">
            <Label for="edit-note">Note</Label>
            <Input id="edit-note" bind:value={editNote} />
          </div>
        </div>
      {/if}

      <FormError issues={fieldState?.typing ? undefined : heldReasons} />

      <Dialog.Footer class="gap-2">
        <Button type="button" variant="outline" onclick={resetAndClose}>Cancel</Button>
        <Button type="submit" disabled={submission.busy || heldReasons.length > 0}>
          {#if submission.busy}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Saving...
          {:else}
            Save
          {/if}
        </Button>
      </Dialog.Footer>
    </form>
  </Dialog.Content>
</Dialog.Root>

<AddFoodDialog
  bind:open={showEditFoodDialog}
  onOpenChange={(value) => {
    showEditFoodDialog = value;
    if (!value) foodToEdit = null;
  }}
  initialFood={foodToEdit}
  {categories}
  onSave={handleFoodSaved}
/>
