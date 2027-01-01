<script lang="ts">
  import { GlucoseUnavailable } from "#lib/components/shared/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { formatGlucoseDelta, relativeAge } from "#lib/utils/formatting.js";
  import { shownGlucose, shownTrend } from "#lib/utils/shown-glucose.svelte.js";
  import { getDirectionInfo } from "#lib/utils/direction-info.svelte.js";
  import { deltaColorClass } from "@nocturne/ui/glucose";
  import {
    displayedGlucose,
    isShownReadingStale,
  } from "#lib/stores/current-glucose-status.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { getGlucoseStatusClass } from "#lib/utils/glucose-status.js";

  const realtimeStore = getRealtimeStore();

  const units = $derived(glucoseUnits.current);
  const glucose = displayedGlucose(realtimeStore);
  const value = $derived(glucose.value);
  const readingAge = $derived(relativeAge(glucose.mills, { now: serverTime(realtimeStore.now) }));

  const displayBG = $derived(
    value === null ? "" : shownGlucose(value, glucose.outsideSensorRange, units)
  );

  const isStale = $derived(isShownReadingStale(realtimeStore, glucose));
  const trend = $derived(shownTrend(glucose, isStale));
  const isDisconnected = $derived(realtimeStore.connectionUnavailable);
  const isDimmed = $derived(isStale || isDisconnected);
  const hasData = $derived(value !== null);

  const statusClass = $derived(isStale ? "" : getGlucoseStatusClass(glucose.status));

  const statusText = $derived(isDisconnected ? "Connection error" : readingAge);
</script>

<div class="flex items-center gap-3 border-b px-3 py-2 text-sm" class:opacity-50={isDimmed}>
  {#if hasData}
    <span class="font-mono font-semibold {statusClass}">
      {displayBG}
    </span>
    {#if trend}
      <span class="flex items-center gap-1 text-muted-foreground">
        {#if trend.direction !== null}
          {@const Icon = getDirectionInfo(trend.direction).icon}
          <Icon class="h-3.5 w-3.5 {deltaColorClass(trend.direction)}" />
        {/if}
        {formatGlucoseDelta(trend.change, units)}
      </span>
    {/if}
    <span class="ml-auto text-xs {isDisconnected ? 'text-destructive' : 'text-muted-foreground'}">
      {statusText}
    </span>
  {:else if !glucose.readFailed && realtimeStore.awaitsFirstRead("glucose")}
    <Skeleton class="h-4 w-24" role="status" aria-label="Loading" />
  {:else}
    <GlucoseUnavailable
      class="text-muted-foreground"
      refused={glucose.readRefused}
      failed={glucose.readFailed}
      empty="No data"
    />
  {/if}
</div>
