<script lang="ts">
  import type { Entry } from "#lib/api/index.js";
  import {
    Card,
    CardAction,
    CardContent,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import {
    EmptyState,
    NotAvailable,
    ReadFailed,
    ReadGapNote,
    ReadPending,
  } from "#lib/components/shared/index.js";

  import { getRealtimeStore, RECENT_READINGS } from "#lib/stores/realtime-store.svelte.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { formatGlucoseDelta, getUnitLabel, time } from "#lib/utils/formatting.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import { rangeSideOf, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { deltaColorClass, shownDirection } from "@nocturne/ui/glucose";

  interface ComponentProps {
    entries?: Entry[];
    maxEntries?: number;
  }

  let { entries, maxEntries = RECENT_READINGS }: ComponentProps = $props();

  const realtimeStore = getRealtimeStore();

  // Use realtime store entries as fallback when entries prop not provided
  // The store also holds the entries of meters and calibrations, which carry no sensor value.
  const displayEntries = $derived(
    (entries ?? realtimeStore.entries).filter((entry) => entry.type === "sgv" && entry.sgv)
  );
  const recentEntries = $derived(displayEntries.slice(0, maxEntries));

  // A full card lists nothing older than its last row, so an earlier gap hides nothing from it.
  const listedSince = $derived(
    recentEntries.length < maxEntries ? 0 : (recentEntries.at(-1)?.mills ?? 0)
  );
  const lacksReadings = $derived(!entries && realtimeStore.lacksRowsSince(listedSince, "glucose"));

  // Get units preference
  const units = $derived(glucoseUnits.current);
  const unitLabel = $derived(getUnitLabel(units));
</script>

<Card class="@container">
  <CardHeader class="px-3 @md:px-6">
    <CardTitle>Recent readings</CardTitle>
    {#if lacksReadings && recentEntries.length > 0}
      <CardAction><ReadGapNote /></CardAction>
    {/if}
  </CardHeader>
  <CardContent class="px-3 @md:px-6">
    {#if recentEntries.length > 0}
      <ul class="m-0 list-none divide-y divide-border p-0">
        {#each recentEntries as entry, i (entry._id || `${entry.mills}-${i}`)}
          {@const side = rangeSideOf(entry.outsideSensorRange)}
          {@const direction = shownDirection(entry.direction, side)}
          {@const Icon = direction === null ? null : getDirectionInfo(direction).icon}
          <li class="flex items-center justify-between py-2.5">
            <div class="flex items-center gap-2 @md:gap-3">
              <div>
                <div class="font-medium tabular-nums">
                  {shownGlucose(entry.sgv!, side, units)}
                  {#if !side}
                    {unitLabel}
                  {/if}
                  {#if entry.notes}
                    - {entry.notes}
                  {/if}
                </div>
                <div class="text-sm text-muted-foreground">
                  {time(entry.mills!)}
                </div>
              </div>
            </div>
            <div class="flex items-center gap-2 text-sm text-muted-foreground">
              {#if
                entry.delta !== undefined &&
                !side &&
                !rangeSideOf(displayEntries[i + 1]?.outsideSensorRange)
              }
                {formatGlucoseDelta(entry.delta, units)}
              {:else}
                —
              {/if}
              {#if Icon}
                <Icon class="h-4 w-4 {deltaColorClass(direction)}" />
              {:else}
                <span class="size-4"></span>
              {/if}
            </div>
          </li>
        {/each}
      </ul>
    {:else if !entries && realtimeStore.readRefused("glucose")}
      <NotAvailable />
    {:else if !entries && realtimeStore.readFailed("glucose")}
      <ReadFailed compact message="Could not load the glucose readings." />
    {:else if !entries && realtimeStore.awaitsFirstRead("glucose")}
      <ReadPending />
    {:else}
      <EmptyState art="clock" size="compact" title="No recent entries" />
    {/if}
  </CardContent>
</Card>
