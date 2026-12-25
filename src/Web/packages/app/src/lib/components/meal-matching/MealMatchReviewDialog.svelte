<script lang="ts">
  import { fromAbsolute } from "@internationalized/date";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import { timeOnDay } from "#lib/utils/date-range.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { formatShortDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { toast } from "svelte-sonner";
  import { FormError, useToastSubmission } from "#lib/forms/index.js";
  import { missingFoodAmount, holdReasons } from "#lib/components/entries/held-save.svelte.js";
  import { numberFields, type NumberFields } from "#lib/components/entries/number-fields.js";
  import {
    getFoodEntry,
    getSuggestions,
    acceptMatch,
    dismissMatch,
    getFoodsWithoutCarbs,
  } from "#lib/api/generated/mealMatchings.generated.remote.js";
  import { getMeals } from "#lib/api/generated/nutritions.generated.remote.js";
  import type {
    InAppNotificationDto,
    ConnectorFoodEntry,
    SuggestedMealMatch,
  } from "@nocturne/api-client";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";

  interface Props {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    notification?: InAppNotificationDto | null;
    match?: SuggestedMealMatch | null;
    onComplete?: () => void;
    /**
     * Set when the host marks the matched meal itself; the dialog then leaves out its own
     * "accepted" toast.
     */
    onAccepted?: (carbIntakeId: string) => void;
  }

  let {
    open = $bindable(),
    onOpenChange,
    notification = null,
    match = null,
    onComplete,
    onAccepted,
  }: Props = $props();

  // Form state
  /**
   * Null while the field is empty: the carbs of the food are unknown and none are typed, or they
   * were cleared.
   */
  let carbs = $state<number | null>(null);
  let selectedTime = $state<string>(""); // HH:mm format for time input
  const accept = useToastSubmission("Failed to accept meal match");
  const dismiss = useToastSubmission("Failed to dismiss meal match");

  // Extract data from notification OR match
  const carbIntakeId = $derived(
    match?.carbIntakeId ?? notification?.metadata?.["carbIntakeId"]?.toString() ?? ""
  );
  const carbIntakeCarbs = $derived(
    match?.carbIntakeCarbs ?? (Number(notification?.metadata?.["carbIntakeCarbs"]) || 0)
  );
  const carbIntakeMills = $derived(
    match?.carbIntakeMills ?? (Number(notification?.metadata?.["carbIntakeMills"]) || 0)
  );
  const notifiedCarbs = $derived(notification?.metadata?.["foodEntryCarbs"]);
  /** Null when the source did not send the carbs. */
  const foodEntryCarbs = $derived(
    match ? (match.carbs ?? null) : notifiedCarbs == null ? null : Number(notifiedCarbs) || 0
  );
  const consumedAtMills = $derived(
    match?.consumedAt
      ? new Date(match.consumedAt).getTime()
      : Number(notification?.metadata?.["consumedAtMills"]) || 0
  );
  const foodEntryId = $derived(match?.foodEntryId ?? notification?.sourceId ?? "");

  const foodEntryQuery = $derived(open && foodEntryId ? getFoodEntry(foodEntryId) : null);
  retainQuery(() => foodEntryQuery);
  const foodEntry = $derived<ConnectorFoodEntry | null>(foodEntryQuery?.current ?? null);

  // Get food name from match (immediately) or foodEntry (after load)
  const foodName = $derived(
    foodEntry?.foodName ?? foodEntry?.mealName ?? match?.foodName ?? match?.mealName ?? "Food"
  );

  const zone = $derived(reportTimeZone());

  /** The `HH:mm` a time input takes. */
  function formatTimeInput(mills: number): string {
    return mills ? fromAbsolute(mills, zone).toString().slice(11, 16) : "";
  }

  /** The `YYYY-MM-DD` a date input takes. */
  function formatDateInput(mills: number): string {
    return mills ? fromAbsolute(mills, zone).toString().slice(0, 10) : "";
  }

  function formatDateDisplay(mills: number): string {
    return mills ? formatShortDate(mills, false, zone) : "";
  }

  // Track selected date separately
  let selectedDate = $state<string>("");

  // Derived times for comparison
  const bolusTimeInput = $derived(formatTimeInput(carbIntakeMills));
  const loggedTimeInput = $derived(formatTimeInput(consumedAtMills));
  const loggedDateInput = $derived(formatDateInput(consumedAtMills));
  const bolusDateInput = $derived(formatDateInput(carbIntakeMills));
  const bolusDateDisplay = $derived(formatDateDisplay(carbIntakeMills));

  // Check which preset is selected (if any)
  const isBolusTime = $derived(selectedTime === bolusTimeInput && selectedDate === bolusDateInput);
  const offersLoggedTime = $derived(
    loggedTimeInput !== "" &&
      (loggedTimeInput !== bolusTimeInput || loggedDateInput !== bolusDateInput)
  );
  const isLoggedTime = $derived(
    offersLoggedTime && selectedTime === loggedTimeInput && selectedDate === loggedDateInput
  );

  // Calculate offset minutes from selected date and time
  const timeOffsetMinutes = $derived.by(() => {
    // The inputs hold no seconds, and not which of the two hours a clock change repeats.
    if (isBolusTime) return 0;
    const selected = isLoggedTime
      ? consumedAtMills
      : timeOnDay(selectedDate, selectedTime, zone)?.getTime();
    if (!carbIntakeMills || !selected) return 0;
    return Math.round((selected - carbIntakeMills) / 60000);
  });

  // Initialize form when dialog opens
  $effect(() => {
    if (open && (notification || match)) {
      carbs = foodEntryCarbs;
      selectedTime = formatTimeInput(carbIntakeMills);
      selectedDate = formatDateInput(carbIntakeMills);
    }
  });

  function resetAndClose() {
    carbs = null;
    selectedTime = "";
    selectedDate = "";
    open = false;
    onOpenChange(false);
  }

  let fieldState = $state<NumberFields>();
  const originalCarbs = $derived(foodEntry ? (foodEntry.carbs ?? null) : foodEntryCarbs);
  // A food with unknown carbs is accepted without an amount, and its carbs stay unknown.
  const heldReasons = $derived(
    holdReasons(fieldState, originalCarbs == null ? undefined : missingFoodAmount(carbs))
  );

  async function handleAccept() {
    if (!foodEntryId || !carbIntakeId) {
      toast.error("Missing required data");
      return;
    }
    if (heldReasons.length > 0) return;

    await accept.run(async () => {
      await acceptMatch({
        foodEntryId,
        carbIntakeId,
        carbs,
        timeOffsetMinutes,
      }).updates(getSuggestions, getFoodsWithoutCarbs, getMeals);
      if (onAccepted) onAccepted(carbIntakeId);
      else toast.success("Meal match accepted");
      onComplete?.();
      resetAndClose();
    });
  }

  async function handleDismiss() {
    if (!foodEntryId) {
      toast.error("Missing food entry ID");
      return;
    }

    await dismiss.run(async () => {
      await dismissMatch({ foodEntryId }).updates(getSuggestions);
      toast.success("Meal match dismissed");
      onComplete?.();
      resetAndClose();
    });
  }

  // Calculate scale factor based on carbs adjustment
  const scaleFactor = $derived(originalCarbs && carbs != null ? carbs / originalCarbs : 1);

  // Scaled values for display
  const scaledServings = $derived(Math.round((foodEntry?.servings ?? 1) * scaleFactor * 100) / 100);

  const scaledProtein = $derived(Math.round((foodEntry?.protein ?? 0) * scaleFactor));

  const scaledFat = $derived(Math.round((foodEntry?.fat ?? 0) * scaleFactor));

  // Check if values have been scaled
  const isScaled = $derived(originalCarbs != null && carbs != null && carbs !== originalCarbs);
</script>

<Dialog.Root bind:open onOpenChange={(value) => !value && resetAndClose()}>
  <Dialog.Content class="max-w-md">
    <Dialog.Header>
      <Dialog.Title>Confirm "{foodName}"</Dialog.Title>
      <Dialog.Description>When did you eat this, and how much?</Dialog.Description>
    </Dialog.Header>

    <div class="space-y-6">
      {#if foodEntry}
        <div class="rounded-lg border p-3">
          <div class="font-medium">
            {foodEntry.foodName ?? foodEntry.mealName ?? "Food entry"}
          </div>
          {#if foodEntry.servingDescription}
            <div class="text-sm text-muted-foreground">
              {foodEntry.servingDescription}
              ·
              {#if isScaled}
                <span class="line-through opacity-50">{foodEntry.servings ?? 1}</span>
                <span class="font-medium text-foreground">
                  {plural(scaledServings, ["# portion", "# portions"])}
                </span>
              {:else}
                {plural(foodEntry.servings ?? 1, ["# portion", "# portions"])}
              {/if}
            </div>
          {/if}
          <div class="mt-1 text-sm text-muted-foreground">
            {#if originalCarbs == null}
              Carbs unknown
            {:else if isScaled}
              <span class="line-through opacity-50">{foodEntry.carbs}g</span>
              <span class="font-medium text-foreground">{carbs}g</span> carbs
            {:else}
              {foodEntry.carbs}g carbs
            {/if}
            {#if foodEntry.protein}
              ·
              {#if isScaled}
                <span class="line-through opacity-50">{foodEntry.protein}g</span>
                <span class="font-medium text-foreground">{scaledProtein}g</span>
              {:else}
                {foodEntry.protein}g
              {/if}
              protein
            {/if}
            {#if foodEntry.fat}
              ·
              {#if isScaled}
                <span class="line-through opacity-50">{foodEntry.fat}g</span>
                <span class="font-medium text-foreground">{scaledFat}g</span>
              {:else}
                {foodEntry.fat}g
              {/if}
              fat
            {/if}
          </div>
        </div>
      {/if}

      <div class="space-y-2" {@attach numberFields((fields) => (fieldState = fields))}>
        <Label for="carbs">Carbs (g)</Label>
        <div class="flex items-center gap-2">
          <Input
            id="carbs"
            type="number"
            step="1"
            min="0"
            bind:value={carbs}
            class="tabular-nums"
          />
          {#if carbIntakeCarbs > 0 && carbs !== carbIntakeCarbs}
            <Button
              type="button"
              variant="outline"
              size="sm"
              onclick={() => (carbs = carbIntakeCarbs)}
            >
              {originalCarbs == null ? "Use" : "Scale to"}
              {carbIntakeCarbs}g
            </Button>
          {/if}
        </div>
        <p class="text-xs text-muted-foreground">
          The logged carb entry has {carbIntakeCarbs}g total carbs
        </p>
        {#if originalCarbs == null}
          <p class="text-xs text-muted-foreground">
            The carbs of this food are unknown. Leave the field empty to keep them unknown.
          </p>
        {/if}
        <FormError issues={fieldState?.typing ? undefined : heldReasons} />
      </div>

      <div class="space-y-2">
        <Label for="eat-time">When did you eat?</Label>
        <div class="flex items-center gap-2">
          <Input id="eat-date" type="date" bind:value={selectedDate} class="w-36" />
          <Input id="eat-time" type="time" bind:value={selectedTime} class="w-28" />
          {#if timeOffsetMinutes !== 0}
            <span class="text-sm text-muted-foreground">
              ({timeOffsetMinutes > 0 ? "+" : ""}{timeOffsetMinutes} min)
            </span>
          {/if}
        </div>
        <TimeZoneLine />
        <div class="flex items-center gap-2 mt-2">
          <Button
            type="button"
            variant={isBolusTime ? "default" : "outline"}
            size="sm"
            onclick={() => {
              selectedTime = bolusTimeInput;
              selectedDate = bolusDateInput;
            }}
          >
            Bolus time ({bolusDateDisplay})
          </Button>
          {#if offersLoggedTime}
            <Button
              type="button"
              variant={isLoggedTime ? "default" : "outline"}
              size="sm"
              onclick={() => {
                selectedTime = loggedTimeInput;
                selectedDate = loggedDateInput;
              }}
            >
              Logged time
            </Button>
          {/if}
        </div>
      </div>
    </div>

    <Dialog.Footer class="gap-2 sm:gap-0">
      <Button
        type="button"
        variant="outline"
        onclick={handleDismiss}
        disabled={dismiss.busy || accept.busy}
      >
        Dismiss
      </Button>
      <div class="flex-1"></div>
      <Button type="button" variant="outline" onclick={resetAndClose}>Cancel</Button>
      <Button
        type="button"
        onclick={handleAccept}
        disabled={accept.busy || dismiss.busy || heldReasons.length > 0}
      >
        {accept.busy ? "Saving..." : "Accept"}
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
