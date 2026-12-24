<script lang="ts">
  import WidgetCard from "./WidgetCard.svelte";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { time } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import {
    EmptyState,
    NotAvailable,
    ReadFailed,
    ReadGapNote,
    ReadPending,
  } from "#lib/components/shared/index.js";

  const realtimeStore = getRealtimeStore();

  const sixHoursAgo = $derived(realtimeStore.nowMinute - 6 * 60 * 60 * 1000);

  const windowMeals = $derived(
    realtimeStore.carbIntakes
      .filter((c) => (c.mills ?? 0) > sixHoursAgo && (c.carbs ?? 0) > 0)
      .sort((a, b) => (b.mills ?? 0) - (a.mills ?? 0))
  );
  const lacksMeals = $derived(realtimeStore.lacksRowsSince(sixHoursAgo, "carbIntakes"));

  // Total carbs in the period
  const totalCarbs = $derived(
    Number(windowMeals.reduce((sum, c) => sum + (c.carbs ?? 0), 0).toFixed(1))
  );

  // Last meal time
  const lastMealTime = $derived(windowMeals[0]?.mills);
  const lacksLastMeal = $derived(realtimeStore.lacksRowsSince(lastMealTime ?? 0, "carbIntakes"));
</script>

<WidgetCard title="Recent meals">
  {#if windowMeals.length > 0}
    <div class="space-y-2">
      <div class="flex items-center justify-between gap-2">
        <span class="shrink-0 text-2xl font-bold">{lacksMeals ? "---" : totalCarbs}g</span>
        {#if lacksMeals}
          <ReadGapNote class="text-right" />
        {:else}
          <Badge variant="secondary">
            {plural(windowMeals.length, ["# meal", "# meals"])}
          </Badge>
        {/if}
      </div>
      <div class="text-xs text-muted-foreground">
        {#if lacksLastMeal}
          Last: ---
        {:else if lastMealTime}
          Last: {time(lastMealTime)}
        {/if}
      </div>
      <div class="flex flex-wrap gap-1 mt-1">
        {#each windowMeals.slice(0, 3) as carbIntake (carbIntake.id)}
          <Badge variant="outline">{carbIntake.carbs ?? 0}g</Badge>
        {/each}
      </div>
    </div>
  {:else if realtimeStore.readRefused("carbIntakes")}
    <NotAvailable />
  {:else if realtimeStore.readFailed("carbIntakes")}
    <ReadFailed compact message="Could not load the recent meals." />
  {:else if realtimeStore.awaitsFirstRead("carbIntakes")}
    <ReadPending />
  {:else}
    <EmptyState art="apple" size="compact" title="No recent meals" />
  {/if}
</WidgetCard>
