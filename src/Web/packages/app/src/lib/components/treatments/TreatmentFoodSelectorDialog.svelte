<script lang="ts">
  import { randomUUID } from "#lib/utils/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { toast } from "svelte-sonner";
  import { FormError, toastSaved, useToastSubmission } from "#lib/forms/index.js";
  import { missingFoodAmount, holdReasons } from "#lib/components/entries/held-save.svelte.js";
  import { numberFields, type NumberFields } from "#lib/components/entries/number-fields.js";
  import {
    CarbIntakeFoodInputMode,
    type Food,
    type CarbIntakeFoodRequest,
  } from "#lib/api/index.js";
  import {
    getFoods as getAllFoods,
    createFood as createNewFood,
    updateFood as updateExistingFood,
  } from "#lib/api/generated/foods.generated.remote.js";
  import {
    getFavorites as getFavoriteFoods,
    addFavorite as addFavoriteFood,
    removeFavorite as removeFavoriteFood,
    getRecentFoods,
  } from "#lib/api/generated/foods.generated.remote.js";
  import FoodSearchCombobox from "./FoodSearchCombobox.svelte";
  import FoodNutritionalForm from "./FoodNutritionalForm.svelte";
  import TreatmentPortionsForm from "./TreatmentPortionsForm.svelte";
  import {
    DEFAULT_GI,
    DEFAULT_PORTION,
    DEFAULT_UNIT,
    foodCategoryMap,
    newFoodFrom,
  } from "#lib/components/food/index.js";

  interface Props {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    /** `carbs` is what the food adds, also for a request that gives only its portions. */
    onSubmit: (request: CarbIntakeFoodRequest, displayName: string, carbs: number) => void;
    /** Total carbs from the treatment */
    totalCarbs?: number;
    /** Remaining unspecified carbs */
    unspecifiedCarbs?: number;
    /** Whether the owner's `onSubmit` is still in flight. */
    submitting?: boolean;
  }

  let {
    open = $bindable(),
    onOpenChange,
    onSubmit,
    totalCarbs = 0,
    unspecifiedCarbs = 0,
    submitting = false,
  }: Props = $props();

  // Food lists
  let favorites = $state<Food[]>([]);
  let recents = $state<Food[]>([]);
  let allFoods = $state<Food[]>([]);

  // Combobox state
  let searchQuery = $state("");

  // Selected/editing food state
  let selectedFood = $state<Food | null>(null);
  let originalFood = $state<Food | null>(null);
  let isCreatingNew = $state(false);
  let isLoggingWithoutSaving = $state(false);

  function emptyFoodDraft(name = ""): Food {
    return {
      type: "food",
      name,
      category: "",
      subcategory: "",
      portion: DEFAULT_PORTION,
      unit: DEFAULT_UNIT,
      carbs: undefined,
      fat: 0,
      protein: 0,
      energy: 0,
      gi: DEFAULT_GI,
    };
  }

  let foodDraft = $state<Food>(emptyFoodDraft());
  const foodCarbs = $derived(foodDraft.carbs ?? 0);

  // Treatment request fields - both portions and carbs are editable
  let portions = $state<number | null>(1);
  let entryCarbs = $state<number | null>(0);
  let timeOffsetMinutes = $state<number | null>(0);
  let note = $state("");

  // Track which field was last edited
  let lastEditedField = $state<"portions" | "carbs">("portions");

  let fieldState = $state<NumberFields>();
  const heldReasons = $derived(
    holdReasons(
      fieldState,
      missingFoodAmount(lastEditedField === "portions" ? portions : entryCarbs)
    )
  );

  // Track which submit action to take
  let submitAction = $state<"create" | "update" | "saveAsNew">("create");

  const foodSave = useToastSubmission("Failed to save food");
  const favoriteToggle = useToastSubmission("Failed to update favorite");

  async function handleFoodFormSubmit(event: SubmitEvent) {
    event.preventDefault();
    if (heldReasons.length > 0) return;
    await foodSave.run(async () => {
      const foodPayload: Food = {
        ...foodDraft,
        type: "food",
        name: (foodDraft.name ?? "").trim(),
      };

      if (submitAction === "create" || submitAction === "saveAsNew") {
        const newFood: Food = await createNewFood(
          newFoodFrom(foodPayload, submitAction === "saveAsNew" ? originalFood : null)
        );
        allFoods = [...allFoods, newFood];
        selectedFood = newFood;
        originalFood = { ...newFood };
        toastSaved("Food created successfully");

        const request = buildFoodRequest();
        request.foodId = newFood._id!;
        onSubmit(request, newFood.name ?? foodPayload.name ?? "Food", carbsAdded());
      } else if (submitAction === "update" && selectedFood?._id) {
        const updated: Food = await updateExistingFood({
          foodId: selectedFood._id,
          request: { ...foodPayload, _id: selectedFood._id },
        });

        const idx = allFoods.findIndex((f) => f._id === selectedFood?._id);
        if (idx !== -1) {
          allFoods[idx] = { ...allFoods[idx], ...updated };
        }
        originalFood = { ...selectedFood!, ...updated };
        toastSaved("Food updated successfully");

        const request = buildFoodRequest();
        request.foodId = selectedFood._id;
        onSubmit(request, selectedFood?.name ?? "Food", carbsAdded());
      }
    });
  }

  // Handle portions change - recalculate carbs
  function handlePortionsChange(value: number | null) {
    portions = value;
    lastEditedField = "portions";
    if (foodCarbs > 0) {
      entryCarbs = value === null ? null : Math.round(value * foodCarbs * 10) / 10;
    }
  }

  // Handle carbs change - recalculate portions
  function handleCarbsChange(value: number | null) {
    entryCarbs = value;
    lastEditedField = "carbs";
    if (foodCarbs > 0) {
      portions = value === null ? null : Math.round((value / foodCarbs) * 100) / 100;
    }
  }

  /** The carbs the API reads from the request: a food given by portions has the food's own. */
  function carbsAdded(): number {
    if (lastEditedField === "carbs") return entryCarbs ?? 0;
    return Math.round((portions ?? 0) * foodCarbs * 10) / 10;
  }

  // Scale to fill remaining unspecified carbs
  function scaleToFit() {
    if (unspecifiedCarbs > 0) {
      // For log without saving, directly set the carbs
      // For food selection, handleCarbsChange recalculates portions
      if (isLoggingWithoutSaving) {
        entryCarbs = Math.round(unspecifiedCarbs * 10) / 10;
      } else if (foodCarbs > 0) {
        handleCarbsChange(Math.round(unspecifiedCarbs * 10) / 10);
      }
    }
  }

  // Loading states
  let isLoading = $state(false);
  let isSubmitting = $state(false);
  /** The id of the entry being added, kept so that an add after a lost answer makes no second entry. */
  let entryId = randomUUID();
  let attempted = false;
  function nextAttempt() {
    const attempt = { recordId: entryId, isRepeat: attempted };
    attempted = true;
    return attempt;
  }

  // Derived: check if any field has been edited
  const hasEdits = $derived.by(() => {
    if (!originalFood) return false;
    return (
      (foodDraft.name ?? "") !== (originalFood.name ?? "") ||
      (foodDraft.category ?? "") !== (originalFood.category ?? "") ||
      (foodDraft.subcategory ?? "") !== (originalFood.subcategory ?? "") ||
      (foodDraft.portion ?? DEFAULT_PORTION) !== (originalFood.portion ?? DEFAULT_PORTION) ||
      (foodDraft.unit ?? DEFAULT_UNIT) !== (originalFood.unit ?? DEFAULT_UNIT) ||
      (foodDraft.carbs ?? 0) !== (originalFood.carbs ?? 0) ||
      (foodDraft.fat ?? 0) !== (originalFood.fat ?? 0) ||
      (foodDraft.protein ?? 0) !== (originalFood.protein ?? 0) ||
      (foodDraft.energy ?? 0) !== (originalFood.energy ?? 0) ||
      (foodDraft.gi ?? DEFAULT_GI) !== (originalFood.gi ?? DEFAULT_GI)
    );
  });

  const categories = $derived(foodCategoryMap(allFoods));

  $effect(() => {
    if (!open) {
      entryId = randomUUID();
      attempted = false;
      resetForm();
      return;
    }
    void loadFoods();
  });

  async function loadFoods() {
    isLoading = true;
    try {
      // Use Promise.allSettled to handle auth-required endpoints gracefully
      // favorites and recents require authentication, but allFoods doesn't
      const [favoriteResult, recentResult, allResult] = await Promise.allSettled([
        getFavoriteFoods(),
        getRecentFoods({ limit: 5 }),
        getAllFoods(undefined),
      ]);

      // Extract successful results, defaulting to empty arrays on failure
      favorites = favoriteResult.status === "fulfilled" ? favoriteResult.value : [];
      recents = recentResult.status === "fulfilled" ? recentResult.value : [];
      allFoods = allResult.status === "fulfilled" ? allResult.value : [];

      // Log any failures for debugging (but don't fail the whole operation)
      if (favoriteResult.status === "rejected") {
        console.debug("Could not load favorites (user may not be authenticated)");
      }
      if (recentResult.status === "rejected") {
        console.debug("Could not load recent foods (user may not be authenticated)");
      }
      if (allResult.status === "rejected") {
        console.error("Failed to load food list:", allResult.reason);
      }
    } catch (err) {
      console.error("Failed to load foods:", err);
    } finally {
      isLoading = false;
    }
  }

  function resetForm() {
    selectedFood = null;
    originalFood = null;
    isCreatingNew = false;
    isLoggingWithoutSaving = false;
    searchQuery = "";

    foodDraft = emptyFoodDraft();

    // Reset treatment fields
    portions = 1;
    entryCarbs = 0;
    timeOffsetMinutes = 0;
    note = "";
    lastEditedField = "portions";
    isSubmitting = false;
    submitAction = "create";
  }

  function selectFood(food: Food) {
    selectedFood = food;
    originalFood = { ...food };

    foodDraft = { ...food };

    // Reset treatment fields - initialize carbs based on 1 portion
    portions = 1;
    entryCarbs = food.carbs ?? 0;
    timeOffsetMinutes = 0;
    note = "";
    lastEditedField = "portions";
    isCreatingNew = false;
    isLoggingWithoutSaving = false;
  }

  function startCreateNew() {
    selectedFood = null;
    originalFood = null;
    isCreatingNew = true;
    isLoggingWithoutSaving = false;

    foodDraft = emptyFoodDraft(searchQuery.trim());

    // Reset treatment fields
    portions = 1;
    entryCarbs = null;
    timeOffsetMinutes = 0;
    note = "";
    lastEditedField = "portions";
  }

  function startLogWithoutSaving() {
    selectedFood = null;
    originalFood = null;
    isCreatingNew = false;
    isLoggingWithoutSaving = true;

    // Use search query as the note (describes what was eaten)
    note = searchQuery.trim();
    foodDraft = emptyFoodDraft();

    // Reset treatment fields - user will enter carbs directly
    portions = 1;
    entryCarbs = 0;
    timeOffsetMinutes = 0;
    lastEditedField = "carbs";
  }

  function toggleFavorite(food: Food) {
    const foodId = food._id;
    if (!foodId) return;
    return favoriteToggle.run(async () => {
      if (favorites.some((fav) => fav._id === foodId)) {
        await removeFavoriteFood(foodId);
        favorites = favorites.filter((fav) => fav._id !== foodId);
      } else {
        await addFavoriteFood(foodId);
        favorites = [...favorites, food].sort((a, b) => (a.name ?? "").localeCompare(b.name ?? ""));
        recents = recents.filter((recent) => recent._id !== foodId);
      }
    });
  }

  function buildFoodRequest(): CarbIntakeFoodRequest {
    const request: CarbIntakeFoodRequest = {
      ...nextAttempt(),
      timeOffsetMinutes: timeOffsetMinutes ?? 0,
      note: note.trim() || undefined,
      inputMode:
        lastEditedField === "portions"
          ? CarbIntakeFoodInputMode.Portions
          : CarbIntakeFoodInputMode.Carbs,
    };

    if (lastEditedField === "portions") {
      request.portions = portions ?? undefined;
    } else {
      request.carbs = entryCarbs ?? undefined;
    }

    return request;
  }

  function handleAddFood() {
    if (!selectedFood?._id || heldReasons.length > 0) return;

    const request = buildFoodRequest();
    request.foodId = selectedFood._id;

    isSubmitting = true;
    onSubmit(request, selectedFood?.name ?? "Food", carbsAdded());
    isSubmitting = false;
  }

  // Handle logging without saving - submit with no foodId, just carbs and note
  function handleLogWithoutSaving() {
    if (heldReasons.length > 0) return;
    if (!entryCarbs || entryCarbs <= 0) {
      toast.error("Enter the carbs amount");
      return;
    }

    const request: CarbIntakeFoodRequest = {
      ...nextAttempt(),
      foodId: undefined,
      carbs: entryCarbs,
      timeOffsetMinutes: timeOffsetMinutes ?? 0,
      note: note.trim() || undefined,
      inputMode: CarbIntakeFoodInputMode.Carbs,
    };

    isSubmitting = true;
    onSubmit(request, note.trim() || "Other", entryCarbs);
    isSubmitting = false;
  }

  // Derived: show form when food selected, creating new, or logging without saving
  const showForm = $derived(selectedFood !== null || isCreatingNew || isLoggingWithoutSaving);

  // Derived: show simple carbs form for logging without saving
  const showSimpleCarbsForm = $derived(isLoggingWithoutSaving);

  // Derived: can submit
  const canSubmit = $derived(
    (selectedFood !== null ||
      (isCreatingNew && (foodDraft.name ?? "").trim()) ||
      (isLoggingWithoutSaving && (entryCarbs ?? 0) > 0)) &&
      heldReasons.length === 0 &&
      !isSubmitting &&
      !submitting &&
      !foodSave.busy
  );
</script>

<Dialog.Root bind:open {onOpenChange}>
  <Dialog.Content class="max-w-4xl max-h-[90vh] overflow-y-auto">
    <Dialog.Header>
      <Dialog.Title>Add food</Dialog.Title>
      <Dialog.Description>Search for an existing food or create a new one.</Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4">
      <!-- Food search combobox -->
      <FoodSearchCombobox
        {allFoods}
        {favorites}
        {recents}
        {selectedFood}
        bind:searchQuery
        {isLoading}
        onSelect={selectFood}
        onCreateNew={startCreateNew}
        onLogWithoutSaving={startLogWithoutSaving}
      />

      <!-- Log without saving - just show a message, then share the "How much did you eat?" section below -->
      {#if showSimpleCarbsForm}
        <div class="border-t pt-4">
          <div class="rounded-lg border bg-muted/30 p-3 text-sm text-muted-foreground">
            Log carbs without creating a food entry. The note will be saved with this entry.
          </div>
        </div>
      {:else if showForm}
        <!-- Nutritional fields form -->
        <FoodNutritionalForm
          bind:draft={foodDraft}
          {selectedFood}
          {favorites}
          {categories}
          {isCreatingNew}
          favoriteBusy={favoriteToggle.busy}
          onToggleFavorite={() => selectedFood && toggleFavorite(selectedFood)}
          onsubmit={handleFoodFormSubmit}
        />
      {/if}

      <!-- Treatment request fields - shared between food selection and log without saving -->
      {#if showForm || showSimpleCarbsForm}
        <!-- New for each choice: a field keeps text that it cannot read. -->
        {#key `${selectedFood?._id}:${isCreatingNew}:${isLoggingWithoutSaving}`}
          <div class="space-y-4" {@attach numberFields((fields) => (fieldState = fields))}>
            <TreatmentPortionsForm
              bind:portions
              bind:entryCarbs
              bind:timeOffsetMinutes
              bind:note
              {foodCarbs}
              {totalCarbs}
              {unspecifiedCarbs}
              showPortions={!showSimpleCarbsForm}
              onScaleToFit={scaleToFit}
              onPortionsChange={handlePortionsChange}
              onCarbsChange={handleCarbsChange}
            />
            <FormError issues={fieldState?.typing ? undefined : heldReasons} />
          </div>
        {/key}
      {/if}
    </div>

    <Dialog.Footer class="gap-2 flex-wrap">
      <Button type="button" variant="outline" onclick={() => onOpenChange(false)}>Cancel</Button>

      {#if isLoggingWithoutSaving}
        <!-- Logging without saving food -->
        <Button
          type="button"
          onclick={handleLogWithoutSaving}
          disabled={!canSubmit || isSubmitting || submitting}
        >
          {isSubmitting || submitting ? "Logging..." : "Log carbs"}
        </Button>
      {:else if isCreatingNew}
        <!-- Creating new food - submit the create form -->
        <Button
          type="submit"
          form="food-form"
          disabled={!canSubmit || foodSave.busy}
          onclick={() => {
            submitAction = "create";
          }}
        >
          {#if foodSave.busy}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Saving...
          {:else}
            Save & add
          {/if}
        </Button>
      {:else if selectedFood && hasEdits}
        <!-- Existing food with edits -->
        <Button
          type="submit"
          form="food-form"
          variant="outline"
          disabled={!canSubmit || foodSave.busy}
          onclick={() => {
            submitAction = "saveAsNew";
          }}
        >
          {#if foodSave.busy}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Saving...
          {:else}
            Save as new
          {/if}
        </Button>
        <Button
          type="submit"
          form="food-form"
          disabled={!canSubmit || foodSave.busy}
          onclick={() => {
            submitAction = "update";
          }}
        >
          {#if foodSave.busy}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Updating...
          {:else}
            Update & add
          {/if}
        </Button>
      {:else if selectedFood}
        <!-- Existing food without edits - no form needed -->
        <Button
          type="button"
          onclick={handleAddFood}
          disabled={!canSubmit || isSubmitting || submitting}
        >
          {isSubmitting || submitting ? "Adding..." : "Add food"}
        </Button>
      {:else}
        <!-- No selection yet -->
        <Button type="button" disabled>Add food</Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
