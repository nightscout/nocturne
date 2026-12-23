<!--
  A person's active trackers in a roster row, in the API's order: each by name with its age, or for an event the time
  to it. A tracker at warning level or above takes that level's colour, and a screen reader hears the level first, so
  the colour is never the only sign.
-->
<script lang="ts">
  import type { TenantOverviewItem, V4TrackerStatus } from "@nocturne/api-client";
  import { alertLevelPrefix } from "#lib/components/status-pills/tracker-pill-style.svelte.js";
  import { loudLevel, SEVERITY_STYLES } from "#lib/utils/severity-style.js";
  import { formatAge } from "#lib/components/trackers/age.svelte.js";
  import Lock from "@lucide/svelte/icons/lock";

  interface Props {
    person: TenantOverviewItem;
  }

  const { person }: Props = $props();

  const trackers = $derived(person.trackers);

  function when(tracker: V4TrackerStatus): string {
    const hours = tracker.hoursUntilEvent;
    if (hours != null) {
      // @wc-include
      return hours <= 0 ? "overdue" : `in ${formatAge(hours)}`;
    }
    return tracker.ageHours != null ? formatAge(tracker.ageHours) : "";
  }
</script>

{#if trackers == null}
  <span
    role="img"
    title="You do not have access to this person's trackers"
    aria-label="You do not have access to this person's trackers"
    class="relative inline-flex text-muted-foreground"
  >
    <Lock class="size-4" aria-hidden="true" />
  </span>
{:else if trackers.length > 0}
  <ul class="flex flex-wrap gap-x-2 text-xs tabular-nums">
    {#each trackers as tracker (tracker.id)}
      {@const level = loudLevel(tracker.urgency)}
      {@const prefix = alertLevelPrefix(level)}
      <li
        class="max-w-full truncate {SEVERITY_STYLES[level].text || 'text-muted-foreground'}"
        data-testid="tracker"
      >
        {#if prefix}<span class="sr-only">{prefix}</span>{/if}
        {tracker.name}
        {when(tracker)}
      </li>
    {/each}
  </ul>
{/if}
