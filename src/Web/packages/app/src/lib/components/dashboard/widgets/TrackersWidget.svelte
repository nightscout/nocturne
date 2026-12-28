<script lang="ts">
  import WidgetCard from "./WidgetCard.svelte";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import {
    EmptyState,
    NotAvailable,
    ReadFailed,
    ReadGapNote,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import { hasShown, reachedUrgency } from "#lib/components/trackers/schedule.js";
  import { severityStyle } from "#lib/utils/severity-style.js";

  const realtimeStore = getRealtimeStore();

  const trackerData = $derived.by(() => {
    return realtimeStore.trackerInstances
      .map((instance) => {
        const def = realtimeStore.trackerDefinitions.find((d) => d.id === instance.definitionId);
        if (!def) return null;

        if (!hasShown(instance.shownFrom, realtimeStore.now)) return null;

        const age = instance.startedAt
          ? (realtimeStore.now - new Date(instance.startedAt).getTime()) / (1000 * 60 * 60)
          : (instance.ageHours ?? 0);

        const urgency = reachedUrgency(instance, realtimeStore.now);

        return {
          instance,
          definition: def,
          ageHours: age,
          urgency,
          displayAge: age < 24 ? `${Math.floor(age)}h` : `${Math.floor(age / 24)}d`,
        };
      })
      .filter(Boolean)
      .slice(0, 4);
  });

  const hasTrackers = $derived(trackerData.length > 0);
  const readFailed = $derived(realtimeStore.readFailed("trackers"));
</script>

{#snippet gapNote()}
  <ReadGapNote class="text-right" />
{/snippet}

<WidgetCard title="Trackers" subtitleSnippet={hasTrackers && readFailed ? gapNote : undefined}>
  {#if hasTrackers}
    <div class="space-y-1.5">
      {#each trackerData as tracker (tracker?.instance.id)}
        {#if tracker}
          <div
            class="flex items-center justify-between px-2 py-1 rounded border {severityStyle(
              tracker.urgency
            ).tint}"
          >
            <span class="text-xs font-medium truncate max-w-[60%]">
              {tracker.definition.name}
            </span>
            <Badge variant="outline" class="tabular-nums">
              {tracker.displayAge}
            </Badge>
          </div>
        {/if}
      {/each}
    </div>
  {:else if realtimeStore.readRefused("trackers")}
    <NotAvailable />
  {:else if readFailed}
    <ReadFailed compact message="Could not load the trackers. Reload the page to try again." />
  {:else if realtimeStore.awaitsFirstRead("trackers")}
    <ReadPending />
  {:else}
    <EmptyState art="stopwatch" size="compact" title="No active trackers" />
  {/if}
</WidgetCard>
