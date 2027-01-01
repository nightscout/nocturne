<script lang="ts">
  import type { MealSortColumn } from "./meal-sort";
  import type { MealsDay } from "./meal-rows";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Utensils from "@lucide/svelte/icons/utensils";
  import X from "@lucide/svelte/icons/x";
  import type { MealEvent, TreatmentFood, SuggestedMealMatch } from "#lib/api/index.js";
  import SortableColumnHeader from "./SortableColumnHeader.svelte";
  import MealSuggestionRow from "./MealSuggestionRow.svelte";
  import MealFoodRow from "./MealFoodRow.svelte";
  import CarbBreakdownBar from "#lib/components/treatments/CarbBreakdownBar.svelte";
  import FoodEntryDetails from "#lib/components/treatments/FoodEntryDetails.svelte";
  import ConnectorEntryNutrients from "./ConnectorEntryNutrients.svelte";
  import { getMealNameForTime } from "#lib/constants/meal-time-labels.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { formatList, time } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import { PaintedMoment } from "#lib/forms/index.js";

  interface Props {
    days: MealsDay[];
    sortColumn: MealSortColumn;
    sortDirection: "asc" | "desc";
    expandedRows: Set<string>;
    collapsedDates: Set<string>;
    isLoading: boolean;
    /** The rows the filters let through. */
    shownCount: number;
    /** The rows in the date range. */
    rowCount: number;
    suggestionsByCarbIntake: Map<string, SuggestedMealMatch[]>;
    onSort: (column: MealSortColumn) => void;
    onToggleRow: (id: string) => void;
    onToggleDate: (date: string) => void;
    onAddFood: (meal: MealEvent) => void;
    onEditFood: (meal: MealEvent, food: TreatmentFood) => void;
    onUnlinkFood: (meal: MealEvent, food: TreatmentFood) => void;
    onEditInsulin: (meal: MealEvent) => void;
    onAcceptSuggestion: (suggestion: SuggestedMealMatch) => void;
    onDismissSuggestion: (suggestion: SuggestedMealMatch) => void;
    onReviewSuggestion: (suggestion: SuggestedMealMatch) => void;
    /** The meal a match was last accepted into, and how many accepts so far. */
    matched?: { carbIntakeId: string; count: number };
  }

  let {
    days,
    sortColumn,
    sortDirection,
    expandedRows,
    collapsedDates,
    isLoading,
    shownCount,
    rowCount,
    suggestionsByCarbIntake,
    onSort,
    onToggleRow,
    onToggleDate,
    onAddFood,
    onEditFood,
    onUnlinkFood,
    onEditInsulin,
    onAcceptSuggestion,
    onDismissSuggestion,
    onReviewSuggestion,
    matched = { carbIntakeId: "", count: 0 },
  }: Props = $props();

  const zone = $derived(reportTimeZone());

  function getMealLabel(meal: MealEvent): string {
    const foods = meal.foods ?? [];
    if (foods.length === 0) {
      return "Meal";
    }
    if (foods.length === 1 && foods[0].foodName) {
      return foods[0].foodName;
    }
    const date = new Date(meal.carbIntakes?.[0]?.mills ?? Date.now());
    return getMealNameForTime(date, zone);
  }

  function getFoodsSummary(foods: TreatmentFood[] | undefined): string {
    if (!foods || foods.length === 0) return "No foods attributed";
    return formatList(foods.map((f) => f.foodName ?? f.note ?? "Other"));
  }

  const carbTotal = (grams: number, isMinimum: boolean) =>
    isMinimum ? `at least ${grams}g` : `${grams}g`;
</script>

<Card.Root>
  <Card.Content class="@container p-0">
    {#if isLoading}
      <div class="flex items-center justify-center p-12">
        <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
      </div>
    {:else if shownCount === 0}
      <div class="p-6 text-center text-sm text-muted-foreground">
        {rowCount === 0 ? "No meals found in this range." : "No meals match the current filters."}
      </div>
    {:else}
      <Table.Root>
        <Table.Header>
          <Table.Row>
            <Table.Head class="w-12"></Table.Head>
            <Table.Head class="w-24">
              <SortableColumnHeader
                label="Time"
                column="time"
                {sortColumn}
                {sortDirection}
                onSort={() => onSort("time")}
              />
            </Table.Head>
            <Table.Head>
              <SortableColumnHeader
                label="Meal"
                column="meal"
                {sortColumn}
                {sortDirection}
                onSort={() => onSort("meal")}
              />
            </Table.Head>
            <Table.Head class="w-24 text-right">
              <SortableColumnHeader
                label="Carbs"
                column="carbs"
                {sortColumn}
                {sortDirection}
                onSort={() => onSort("carbs")}
              />
            </Table.Head>
            <Table.Head class="w-32 text-right">
              <SortableColumnHeader
                label="Insulin"
                column="insulin"
                {sortColumn}
                {sortDirection}
                onSort={() => onSort("insulin")}
              />
            </Table.Head>
            <Table.Head class="w-32">Status</Table.Head>
            <Table.Head class="w-24"></Table.Head>
          </Table.Row>
        </Table.Header>
        <Table.Body>
          {#each days as day (day.date)}
            {@const isDateCollapsed = collapsedDates.has(day.date)}
            {@const meals = day.rows.flatMap((row) => (row.kind === "meal" ? [row.meal] : []))}
            {@const foods = day.rows.flatMap((row) => (row.kind === "food" ? [row.food] : []))}
            {@const dayTotalCarbs = meals.reduce((sum, m) => sum + (m.totalCarbs ?? 0), 0)}
            {@const dayTotalIsMinimum =
              meals.some((m) => m.totalCarbsIsMinimum) || foods.some((f) => f.carbs == null)}
            {@const dayTotalInsulin = meals.reduce((sum, m) => sum + (m.totalInsulin ?? 0), 0)}
            <!-- Day separator row -->
            <Table.Row
              variant="group"
              class="cursor-pointer"
              onclick={() => onToggleDate(day.date)}
            >
              <Table.Cell class="py-2">
                {#if isDateCollapsed}
                  <ChevronRight class="h-4 w-4 text-muted-foreground" />
                {:else}
                  <ChevronDown class="h-4 w-4 text-muted-foreground" />
                {/if}
              </Table.Cell>
              <Table.Cell colspan={2} class="py-2">
                <div class="flex items-center gap-2 font-medium text-sm">
                  <Calendar class="h-4 w-4 text-muted-foreground" />
                  {day.displayDate}
                  {#if meals.length > 0}
                    <Badge variant="outline" class="ml-2">
                      {plural(meals.length, ["# meal", "# meals"])}
                    </Badge>
                  {/if}
                  {#if foods.length > 0}
                    <Badge variant="outline" class="ml-2">
                      {plural(foods.length, ["# food without a meal", "# foods without a meal"])}
                    </Badge>
                  {/if}
                </div>
              </Table.Cell>

              {#if isDateCollapsed}
                <Table.Cell class="text-right py-2">
                  <span class="ml-auto tabular-nums text-muted-foreground">
                    {carbTotal(dayTotalCarbs, dayTotalIsMinimum)}
                  </span>
                </Table.Cell>
                <Table.Cell class="text-right py-2">
                  {#if dayTotalInsulin > 0}
                    <span class="tabular-nums text-muted-foreground">
                      {dayTotalInsulin.toFixed(1)}U
                    </span>
                  {/if}
                </Table.Cell>
              {/if}
              <Table.Cell colspan={4} class="py-2"></Table.Cell>
            </Table.Row>

            {#if !isDateCollapsed}
              {#each
                day.rows as row, rowIndex (`${day.date}-${rowIndex}-${row.kind === "meal" ? row.meal.carbIntakes?.[0]?.id : row.food.id}`)
              }
                {#if row.kind === "food"}
                  <MealFoodRow
                    food={row.food}
                    mills={row.mills}
                    expanded={expandedRows.has(row.food.id ?? "")}
                    onToggle={() => onToggleRow(row.food.id ?? "")}
                  />
                {:else}
                  {@const meal = row.meal}
                  {@const isExpanded = expandedRows.has(meal.carbIntakes?.[0]?.id ?? "")}
                  {@const mealTime = meal.carbIntakes?.[0]?.mills
                    ? time(meal.carbIntakes[0].mills, { timeZone: zone })
                    : "—"}
                  {@const hasFoods = (meal.foods?.length ?? 0) > 0}
                  {@const totalCarbs = meal.totalCarbs ?? 0}
                  {@const mealSuggestions = (
                    suggestionsByCarbIntake.get(meal.carbIntakes?.[0]?.id ?? "") ?? []
                  ).filter((suggestion) => !meal.isAttributed || suggestion.carbs == null)}

                  <!-- Main meal row -->
                  <Table.Row
                    class="cursor-pointer"
                    data-state={isExpanded ? "open" : "closed"}
                    onclick={() => onAddFood(meal)}
                  >
                    <Table.Cell class="py-3">
                      {#if hasFoods}
                        <Button
                          variant="ghost"
                          size="icon-xs"
                          aria-label="Show the foods of the meal at {mealTime}"
                          aria-expanded={isExpanded}
                          onclick={(e: MouseEvent) => {
                            e.stopPropagation();
                            onToggleRow(meal.carbIntakes?.[0]?.id ?? "");
                          }}
                        >
                          {#if isExpanded}
                            <ChevronDown class="h-4 w-4" />
                          {:else}
                            <ChevronRight class="h-4 w-4" />
                          {/if}
                        </Button>
                      {/if}
                    </Table.Cell>
                    <Table.Cell class="py-3">
                      <div class="text-lg font-semibold tabular-nums">
                        {mealTime}
                      </div>
                    </Table.Cell>
                    <Table.Cell class="py-3">
                      <div class="flex items-center gap-2">
                        <PaintedMoment
                          count={
                            matched.carbIntakeId &&
                            matched.carbIntakeId === meal.carbIntakes?.[0]?.id
                              ? matched.count
                              : 0
                          }
                          artwork="linked-rings"
                          holdMs={2500}
                          artClass="-m-1 size-6"
                        >
                          {#snippet idle()}
                            <Utensils class="h-4 w-4 text-muted-foreground" />
                          {/snippet}
                          <span class="sr-only">Meal match accepted</span>
                        </PaintedMoment>
                        <div>
                          <div class="font-medium">{getMealLabel(meal)}</div>
                          {#if hasFoods}
                            <div class="text-xs text-muted-foreground line-clamp-1">
                              {getFoodsSummary(meal.foods)}
                            </div>
                          {/if}
                        </div>
                      </div>
                    </Table.Cell>
                    <Table.Cell class="py-3">
                      <div class="flex items-center justify-end gap-3">
                        <div class="w-24">
                          <CarbBreakdownBar
                            {totalCarbs}
                            foods={meal.foods ?? []}
                            seedKey={meal.carbIntakes?.[0]?.id}
                          />
                        </div>
                        <span class="text-lg font-semibold tabular-nums">
                          {carbTotal(totalCarbs, meal.totalCarbsIsMinimum ?? false)}
                        </span>
                      </div>
                    </Table.Cell>
                    <Table.Cell class="py-3 text-right">
                      <!-- eslint-disable-next-line no-restricted-syntax -- clickable value inside a table cell -->
                      <button
                        type="button"
                        class="cursor-pointer hover:opacity-80 transition-opacity"
                        onclick={(e) => {
                          e.stopPropagation();
                          onEditInsulin(meal);
                        }}
                      >
                        {#if meal.totalInsulin}
                          <span class="font-medium tabular-nums">
                            {meal.totalInsulin.toFixed(1)}U
                          </span>
                        {:else}
                          <span class="text-muted-foreground">—</span>
                        {/if}
                      </button>
                    </Table.Cell>
                    <Table.Cell class="py-3">
                      <Badge variant={meal.isAttributed ? "secondary" : "outline"}>
                        {meal.isAttributed ? "Attributed" : "Unattributed"}
                      </Badge>
                    </Table.Cell>
                    <Table.Cell class="py-3"></Table.Cell>
                  </Table.Row>

                  <!-- Suggested matches row -->
                  {#if mealSuggestions.length > 0}
                    <!-- eslint-disable-next-line shadcn/no-restyle -- the only row that asks for a decision; the primary rule sets the suggestion apart from the meal it would attribute -->
                    <Table.Row class="bg-primary/5 hover:bg-primary/10 border-l-2 border-l-primary">
                      <Table.Cell colspan={7} class="py-2 px-4">
                        <div class="space-y-2">
                          {#each
                            mealSuggestions as match, matchIndex (`${match.foodEntryId}-${matchIndex}`)
                          }
                            <MealSuggestionRow
                              suggestion={match}
                              onAccept={onAcceptSuggestion}
                              onDismiss={onDismissSuggestion}
                              onReview={onReviewSuggestion}
                            />
                          {/each}
                        </div>
                      </Table.Cell>
                    </Table.Row>
                  {/if}

                  <!-- Expanded details row (only shown when there are foods) -->
                  {#if isExpanded && hasFoods}
                    <Table.Row variant="detail">
                      <Table.Cell colspan={7} class="py-4">
                        <div class="space-y-4 px-4">
                          <!-- Food details -->
                          <div class="space-y-2">
                            <div class="text-sm font-medium">Foods ({meal.foods?.length})</div>
                            <div class="grid gap-2 @xl:grid-cols-2 @4xl:grid-cols-3">
                              {#each meal.foods ?? [] as food (food.id)}
                                <div
                                  class="rounded-lg border bg-card p-3 text-sm transition-colors group relative hover:bg-accent/50"
                                >
                                  <!-- eslint-disable-next-line no-restricted-syntax -- table row region -->
                                  <button
                                    type="button"
                                    onclick={() => onEditFood(meal, food)}
                                    class="w-full text-left cursor-pointer"
                                  >
                                    <div class="font-medium pr-6">
                                      {food.foodName ?? food.note ?? "Other"}
                                    </div>
                                    <FoodEntryDetails {food} class="text-muted-foreground" />
                                  </button>
                                  <Button
                                    variant="ghost-destructive"
                                    size="icon-2xs"
                                    reveal
                                    class="absolute top-2 right-2"
                                    onclick={(e) => {
                                      e.stopPropagation();
                                      onUnlinkFood(meal, food);
                                    }}
                                    title="Unlink food"
                                  >
                                    <X />
                                  </Button>
                                </div>
                              {/each}
                            </div>
                          </div>

                          {#if (meal.connectorEntries?.length ?? 0) > 0}
                            <ConnectorEntryNutrients entries={meal.connectorEntries ?? []} />
                          {/if}

                          <!-- Quick stats -->
                          <div class="flex flex-wrap gap-4 text-sm text-muted-foreground">
                            <span>Attributed: {meal.attributedCarbs ?? 0}g</span>
                            {#if (meal.excessCarbs ?? 0) > 0}
                              <span>The foods are {meal.excessCarbs}g more than the entry.</span>
                            {:else}
                              <span>Unspecified: {meal.unspecifiedCarbs ?? 0}g</span>
                            {/if}
                          </div>
                        </div>
                      </Table.Cell>
                    </Table.Row>
                  {/if}
                {/if}
              {/each}
            {/if}
          {/each}
        </Table.Body>
      </Table.Root>
    {/if}
  </Card.Content>
</Card.Root>
