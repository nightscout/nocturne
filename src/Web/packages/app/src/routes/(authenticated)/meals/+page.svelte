<script lang="ts">
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { distinct, groupBy, toggled } from "#lib/utils/collections.js";
  import { endOfDay, startOfDay } from "#lib/utils/date-range.js";
  import { reportDay, reportTimeZone } from "#lib/reports/report-day.js";
  import { formatLongDate } from "#lib/utils/formatting.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import type {
    MealEvent,
    ConnectorFoodEntry,
    TreatmentFood,
    CarbIntakeFoodRequest,
    SuggestedMealMatch,
  } from "#lib/api/index.js";
  import {
    getMeals,
    addCarbIntakeFood,
    deleteCarbIntakeFood,
  } from "#lib/api/generated/nutritions.generated.remote.js";
  import {
    getSuggestions as getMealMatchingSuggestions,
    getFoodsWithoutCarbs,
    acceptMatch,
    dismissMatch,
  } from "#lib/api/generated/mealMatchings.generated.remote.js";
  import { toast } from "svelte-sonner";
  import { toastSaved, useToastSubmission } from "#lib/forms/index.js";
  import {
    TreatmentFoodSelectorDialog,
    TreatmentFoodEntryEditDialog,
  } from "#lib/components/treatments/index.js";
  import { getMealNameForTime } from "#lib/constants/meal-time-labels.svelte.js";
  import { MealMatchReviewDialog } from "#lib/components/meal-matching/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import MealsFilterBar from "#lib/components/meals/MealsFilterBar.svelte";
  import MealsTable from "#lib/components/meals/MealsTable.svelte";
  import type { MealRow, MealsDay } from "#lib/components/meals/meal-rows.js";
  import MealBolusDialog from "#lib/components/meals/MealBolusDialog.svelte";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import { toIsoString } from "#lib/utils/api-date.js";
  import { Now } from "#lib/hooks/now.svelte.js";

  let dateRange = $state<{ from?: string; to?: string }>({});
  let filterMode = $state<"all" | "unattributed">("all");

  // Sorting state
  type SortColumn = "time" | "meal" | "carbs" | "insulin";
  type SortDirection = "asc" | "desc";
  let sortColumn = $state<SortColumn>("time");
  let sortDirection = $state<SortDirection>("desc");

  // Search and filter state
  let searchQuery = $state("");
  let selectedFoods = $state<string[]>([]);

  let expandedRows = $state<Set<string>>(new Set());
  let collapsedDates = $state<Set<string>>(new Set());

  // Add food dialog state
  let showAddFoodDialog = $state(false);
  let addFoodMeal = $state<MealEvent | null>(null);

  // Edit food entry dialog state
  let showEditFoodEntryDialog = $state(false);
  let editFoodEntry = $state<TreatmentFood | null>(null);
  let editFoodEntryMeal = $state<MealEvent | null>(null);

  // Meal match review dialog state
  let showReviewDialog = $state(false);
  let reviewMatch = $state<SuggestedMealMatch | null>(null);

  // Bolus dialog state
  let showBolusDialog = $state(false);
  let bolusMealCarbId = $state<string | null>(null);

  // Unlink food confirmation state
  let showUnlinkConfirm = $state(false);
  let unlinkTarget = $state<{ meal: MealEvent; food: TreatmentFood } | null>(null);
  const unlink = useToastSubmission("Failed to unlink food");
  const addFood = useToastSubmission("Failed to add food");

  const zone = $derived(reportTimeZone());
  const dayStart = (day: string) => toIsoString(startOfDay(day, zone)) ?? undefined;
  const dayEnd = (day: string) => toIsoString(endOfDay(day, zone)) ?? undefined;

  const queryParams = $derived({
    from: dateRange.from ? dayStart(dateRange.from) : undefined,
    to: dateRange.to ? dayEnd(dateRange.to) : undefined,
    attributed: filterMode === "unattributed" ? false : undefined,
  });

  // Not before the filter bar's date picker has reported its range: a query without one reads
  // every meal, and the picker replaces it as it mounts.
  const mealsQuery = $derived(dateRange.from ? getMeals(queryParams) : null);
  const meals = $derived<MealEvent[]>(mealsQuery?.current ?? []);
  const bolusMeal = $derived(meals.find((m) => m.carbIntakes?.[0]?.id === bolusMealCarbId) ?? null);

  // Query for suggested meal matches using the endpoint. `now` keeps the
  // unfiltered default on the patient's date for a page left open past midnight.
  const now = new Now();
  const suggestionsQueryParams = $derived({
    from: dayStart(dateRange.from ?? reportDay(new Date(now.current))),
    to: dayEnd(dateRange.to ?? reportDay(new Date(now.current))),
  });
  const suggestionsQuery = $derived(getMealMatchingSuggestions(suggestionsQueryParams));
  const suggestedMatches = $derived<SuggestedMealMatch[]>(suggestionsQuery.current ?? []);

  const foodsQuery = $derived(dateRange.from ? getFoodsWithoutCarbs(suggestionsQueryParams) : null);
  const foodsWithoutCarbs = $derived<ConnectorFoodEntry[]>(foodsQuery?.current ?? []);

  // A food on its own has no carb intake to attribute, so the unattributed filter leaves it out.
  const rows = $derived<MealRow[]>([
    ...meals.map((meal) => ({
      kind: "meal" as const,
      meal,
      mills: meal.carbIntakes?.[0]?.mills,
    })),
    ...(filterMode === "unattributed" ? [] : foodsWithoutCarbs).map((food) => ({
      kind: "food" as const,
      food,
      mills: new Date(food.consumedAt ?? 0).getTime(),
    })),
  ]);

  // Loading state - check if data has arrived yet
  const isLoading = $derived(mealsQuery?.current === undefined);

  // Create a map of carbIntakeId -> suggestions for easy lookup
  const suggestionsByCarbIntake = $derived.by(() => {
    const map = groupBy(suggestedMatches, (match) => match.carbIntakeId || null);
    return map;
  });

  // Get unique food names for filter dropdown
  const uniqueFoods = $derived.by(() => {
    return distinct(
      rows.flatMap((row) => foodsOf(row).map((food) => food.foodName || null))
    ).sort();
  });

  /** The foods of a row, by the names the search and the food filter look at. */
  function foodsOf(row: MealRow): { foodName?: string; note?: string }[] {
    return row.kind === "food"
      ? [{ foodName: row.food.foodName, note: row.food.mealName }]
      : (row.meal.foods ?? []);
  }

  // Helper to get the label of a row for sorting
  function getSortLabel(row: MealRow): string {
    if (row.kind === "food") return row.food.foodName || row.food.mealName || "Food entry";
    const meal = row.meal;
    const foods = meal.foods ?? [];
    if (foods.length === 0) return "Meal";
    if (foods.length === 1 && foods[0].foodName) return foods[0].foodName;
    return getMealNameForTime(new Date(meal.carbIntakes?.[0]?.mills ?? Date.now()), zone);
  }

  // Filter and sort the rows
  const shownRows = $derived.by(() => {
    let filtered = rows;

    // Apply search filter
    if (searchQuery.trim()) {
      const query = searchQuery.toLowerCase();
      filtered = filtered.filter((row) => {
        const searchable = foodsOf(row)
          .map((f) => f.foodName ?? f.note)
          .filter(Boolean)
          .join(" ")
          .toLowerCase();
        return searchable.includes(query);
      });
    }

    // Apply food name filter
    if (selectedFoods.length > 0) {
      filtered = filtered.filter((row) =>
        foodsOf(row).some((f) => f.foodName && selectedFoods.includes(f.foodName))
      );
    }

    const total = (row: MealRow, of: "totalCarbs" | "totalInsulin") =>
      row.kind === "meal" ? (row.meal[of] ?? 0) : 0;

    const sorted = [...filtered].sort((a, b) => {
      let comparison = 0;
      switch (sortColumn) {
        case "time":
          comparison = (a.mills ?? 0) - (b.mills ?? 0);
          break;
        case "meal":
          comparison = getSortLabel(a).localeCompare(getSortLabel(b));
          break;
        case "carbs":
          comparison = total(a, "totalCarbs") - total(b, "totalCarbs");
          break;
        case "insulin":
          comparison = total(a, "totalInsulin") - total(b, "totalInsulin");
          break;
      }
      return sortDirection === "asc" ? comparison : -comparison;
    });

    return sorted;
  });

  // Group the rows by date for day separators
  const days = $derived.by((): MealsDay[] => {
    const grouped = groupBy(shownRows, (row) =>
      row.mills ? reportDay(new Date(row.mills)) : null
    );
    return [...grouped].map(([date, rows]) => ({
      date,
      displayDate: formatLongDate(startOfDay(date)),
      rows,
    }));
  });

  // Sorting helper
  function isSortColumn(column: string): column is SortColumn {
    return column === "time" || column === "meal" || column === "carbs" || column === "insulin";
  }

  function toggleSort(col: string) {
    if (!isSortColumn(col)) return;
    if (sortColumn === col) {
      sortDirection = sortDirection === "asc" ? "desc" : "asc";
    } else {
      sortColumn = col;
      sortDirection = col === "time" ? "desc" : "asc";
    }
  }

  function clearAllFilters() {
    searchQuery = "";
    selectedFoods = [];
  }

  function toggleRow(id: string) {
    expandedRows = toggled(expandedRows, id);
  }

  function toggleDate(date: string) {
    collapsedDates = toggled(collapsedDates, date);
  }

  function openAddFood(meal: MealEvent) {
    addFoodMeal = meal;
    showAddFoodDialog = true;
  }

  function openBolusDialog(meal: MealEvent) {
    bolusMealCarbId = meal.carbIntakes?.[0]?.id ?? null;
    showBolusDialog = true;
  }

  function openEditFoodEntry(meal: MealEvent, food: TreatmentFood) {
    editFoodEntryMeal = meal;
    editFoodEntry = food;
    showEditFoodEntryDialog = true;
  }

  function getRemainingCarbsForEntry(meal: MealEvent, entryId: string | undefined): number {
    const totalCarbs = meal.totalCarbs ?? 0;
    const otherAttributedCarbs =
      meal.foods
        ?.filter((f: TreatmentFood) => f.id !== entryId)
        .reduce((sum: number, f: TreatmentFood) => sum + (f.carbs ?? 0), 0) ?? 0;
    return Math.round((totalCarbs - otherAttributedCarbs) * 10) / 10;
  }

  function confirmUnlinkFood(meal: MealEvent, food: TreatmentFood) {
    unlinkTarget = { meal, food };
    showUnlinkConfirm = true;
  }

  async function handleUnlinkFood() {
    if (!unlinkTarget) return;
    const { meal, food } = unlinkTarget;
    const carbIntakeId = meal.carbIntakes?.[0]?.id;
    const foodEntryId = food.id;
    if (!carbIntakeId || !foodEntryId) return;

    await unlink.run(async () => {
      await deleteCarbIntakeFood({
        id: carbIntakeId,
        foodEntryId,
      });
      toast.success("Food unlinked");
      showUnlinkConfirm = false;
      unlinkTarget = null;
      mealsQuery?.refresh();
      foodsQuery?.refresh();
    });
  }

  async function handleFoodEntrySaved() {
    await mealsQuery?.refresh();
  }

  async function handleAddFoodSubmit(request: CarbIntakeFoodRequest) {
    const carbIntakeId = addFoodMeal?.carbIntakes?.[0]?.id;
    if (!carbIntakeId) return;

    await addFood.run(async () => {
      await addCarbIntakeFood({
        id: carbIntakeId,
        request,
      });
      toastSaved("Food added");
      showAddFoodDialog = false;
      addFoodMeal = null;
      mealsQuery?.refresh();
    });
  }

  // Suggested match handlers
  function openReviewDialog(match: SuggestedMealMatch) {
    reviewMatch = match;
    showReviewDialog = true;
  }

  /** The meal a match was last accepted into; its row paints the link. */
  let matched = $state({ carbIntakeId: "", count: 0 });

  /**
   * Under the unattributed filter the accepted meal leaves the list on the next refresh, taking its
   * row's moment with it, so the toast confirms instead.
   */
  function markMatched(carbIntakeId: string) {
    if (filterMode === "unattributed") toast.success("Meal match accepted");
    else matched = { carbIntakeId, count: matched.count + 1 };
  }

  async function handleQuickAccept(match: SuggestedMealMatch) {
    try {
      // Awaited so the row's pending state covers the refresh too, not just the
      // command; otherwise the row is clickable again before it disappears.
      await acceptMatch({
        foodEntryId: match.foodEntryId!,
        carbIntakeId: match.carbIntakeId!,
        carbs: match.carbs ?? null,
        timeOffsetMinutes: 0,
      }).updates(getMealMatchingSuggestions, getFoodsWithoutCarbs, getMeals);
      markMatched(match.carbIntakeId!);
    } catch (err) {
      console.error("Failed to accept match:", err);
      toast.error(describeSubmitError(err, "Failed to accept match"));
    }
  }

  async function handleDismiss(match: SuggestedMealMatch) {
    try {
      await dismissMatch({ foodEntryId: match.foodEntryId! }).updates(
        suggestionsQuery.withOverride((current) =>
          current.filter((s) => s.foodEntryId !== match.foodEntryId)
        )
      );
      toast.success("Match dismissed");
    } catch (err) {
      console.error("Failed to dismiss match:", err);
      toast.error(describeSubmitError(err, "Failed to dismiss match"));
    }
  }
</script>

<svelte:head>
  <title>Meals - Nocturne</title>
  <meta
    name="description"
    content="Review carb intake records and add food breakdowns for better meal documentation"
  />
</svelte:head>

<div class="container mx-auto space-y-6 px-4 py-6">
  <div class="space-y-2 text-center">
    <div class="flex items-center justify-center gap-2 text-sm text-muted-foreground">
      <Calendar class="h-4 w-4" />
      <span>Meals</span>
    </div>
    <h1 class="text-3xl font-bold">Meal attribution</h1>
    <p class="text-muted-foreground">Pair carb intakes with foods when you want more detail.</p>
  </div>

  <div>
    <MealsFilterBar
      bind:dateRange
      bind:filterMode
      bind:searchQuery
      bind:selectedFoods
      {uniqueFoods}
      onClearFilters={clearAllFilters}
    />
  </div>

  {#if foodsQuery?.error}
    <p class="text-sm text-muted-foreground" role="status">
      This page cannot show foods with unknown carbs now. A carb total can be too low.
    </p>
  {/if}

  <div
    {@attach coachmark({
      ...coachFor("feature-intro.meals-matching"),
      completeOn: { event: "click" },
    })}
  >
    <MealsTable
      {days}
      {sortColumn}
      {sortDirection}
      {expandedRows}
      {collapsedDates}
      {isLoading}
      shownCount={shownRows.length}
      rowCount={rows.length}
      {suggestionsByCarbIntake}
      onSort={toggleSort}
      onToggleRow={toggleRow}
      onToggleDate={toggleDate}
      onAddFood={openAddFood}
      onEditFood={openEditFoodEntry}
      onUnlinkFood={confirmUnlinkFood}
      onEditInsulin={openBolusDialog}
      onAcceptSuggestion={handleQuickAccept}
      {matched}
      onDismissSuggestion={handleDismiss}
      onReviewSuggestion={openReviewDialog}
    />
  </div>
</div>

<TreatmentFoodSelectorDialog
  bind:open={showAddFoodDialog}
  onOpenChange={(value) => {
    showAddFoodDialog = value;
    if (!value) addFoodMeal = null;
  }}
  onSubmit={handleAddFoodSubmit}
  submitting={addFood.busy}
  totalCarbs={addFoodMeal?.totalCarbs ?? 0}
  unspecifiedCarbs={addFoodMeal?.unspecifiedCarbs ?? addFoodMeal?.totalCarbs ?? 0}
/>

<TreatmentFoodEntryEditDialog
  bind:open={showEditFoodEntryDialog}
  onOpenChange={(value) => {
    showEditFoodEntryDialog = value;
    if (!value) {
      editFoodEntry = null;
      editFoodEntryMeal = null;
    }
  }}
  entry={editFoodEntry}
  carbIntakeId={editFoodEntryMeal?.carbIntakes?.[0]?.id}
  totalCarbs={editFoodEntryMeal?.totalCarbs ?? 0}
  remainingCarbs={
    editFoodEntryMeal ? getRemainingCarbsForEntry(editFoodEntryMeal, editFoodEntry?.id) : 0
  }
  onSave={handleFoodEntrySaved}
/>

<MealBolusDialog
  bind:open={showBolusDialog}
  onOpenChange={(value) => {
    showBolusDialog = value;
    if (!value) bolusMealCarbId = null;
  }}
  meal={bolusMeal}
  onSave={() => mealsQuery?.refresh()}
/>

<MealMatchReviewDialog
  bind:open={showReviewDialog}
  onOpenChange={(value) => {
    showReviewDialog = value;
    if (!value) reviewMatch = null;
  }}
  match={reviewMatch}
  onAccepted={markMatched}
/>

<ConfirmDialog
  bind:open={showUnlinkConfirm}
  onOpenChange={(o) => {
    if (!o) unlinkTarget = null;
  }}
  title="Unlink food"
  confirmLabel={unlink.busy ? "Removing..." : "Remove"}
  destructive
  busy={unlink.busy}
  onConfirm={handleUnlinkFood}
>
  {#snippet description()}
    {@const name = unlinkTarget?.food.foodName ?? unlinkTarget?.food.note}
    {#if name}
      Remove "{name}" from this meal? The food will remain in your database.
    {:else}
      Remove this food from this meal? The food will remain in your database.
    {/if}
  {/snippet}
</ConfirmDialog>
