<script lang="ts">
  import TrackerPill from "./TrackerPill.svelte";
  import LegacyAgePill from "./LegacyAgePill.svelte";
  import type {
    LegacyConsumableKind,
    LegacyFallbackDto,
    TrackerInstanceDto,
    TrackerDefinitionDto,
  } from "#lib/api/index.js";
  import { TrackerCategory, type RunWithoutSite } from "#lib/api/index.js";
  import { getRunsWithoutSite } from "#lib/api/generated/siteRotations.generated.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import SiteDialog from "#lib/components/sites/SiteDialog.svelte";
  import { refreshOnTrackerChange } from "#lib/components/trackers/refresh-on-tracker-change.svelte.js";
  import { page } from "$app/state";
  import type { SensorReadings } from "#lib/stores/realtime-store.svelte.js";
  import { cn } from "#lib/utils/index.js";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import { whileShown } from "#lib/coach-marks/attach.js";
  import { trackerDefinition, visibleTrackerInstances } from "./tracker-pill-visibility";

  interface TrackerPillBarProps {
    /** Active tracker instances */
    instances: TrackerInstanceDto[];
    /** Tracker definitions for metadata */
    definitions: TrackerDefinitionDto[];
    /** The legacy ages to show after the trackers, already narrowed to the visible ones. */
    fallbacks?: LegacyFallbackDto[];
    /** Epoch milliseconds the reached level is judged against. */
    now: number;
    /** What the CGM sensor last reported of itself, for the details of a sensor's tracker. */
    sensorReadings?: SensorReadings;
    /** Additional CSS classes */
    class?: string;
    /** Callback when complete button is clicked */
    onComplete?: (
      instanceId: string,
      instanceName: string,
      category: TrackerCategory,
      definitionId: string
    ) => void;
    /** Opens the conversion of the legacy ages with one kind selected. */
    onCreateTracker?: (kind: LegacyConsumableKind) => void;
  }

  let {
    instances = [],
    definitions = [],
    fallbacks = [],
    now,
    sensorReadings,
    class: className,
    onComplete,
    onCreateTracker,
  }: TrackerPillBarProps = $props();

  const visibleInstances = $derived(visibleTrackerInstances(instances, definitions, now));

  const runsWithoutSite = satisfiesScope(page.data?.effectivePermissions ?? [], "devices.readwrite")
    ? getRunsWithoutSite()
    : undefined;
  if (runsWithoutSite) refreshOnTrackerChange("active", runsWithoutSite);
  let addingSite = $state.raw<RunWithoutSite>();

  const hasVisiblePills = $derived(visibleInstances.length > 0 || fallbacks.length > 0);
</script>

{#snippet pill(instance: TrackerInstanceDto)}
  {@const run = runsWithoutSite?.current?.find((r) => r.trackerInstanceId === instance.id)}
  <TrackerPill
    {instance}
    definition={trackerDefinition(instance, definitions)}
    {now}
    {sensorReadings}
    {onComplete}
    onAddSite={run ? () => (addingSite = run) : undefined}
  />
{/snippet}

{#if addingSite?.kind}
  <SiteDialog
    kind={addingSite.kind}
    trackerInstanceId={addingSite.trackerInstanceId}
    onClose={() => (addingSite = undefined)}
  />
{/if}

{#if hasVisiblePills}
  <div
    class={cn("flex flex-wrap items-center gap-x-2 gap-y-1", className)}
    data-testid="tracker-pill-bar"
  >
    {#each visibleInstances as instance, index (instance.id)}
      {#if index === 0}
        <div
          class="flex"
          {@attach whileShown(
            coachmark([
              { ...coachFor("tracker-intro.pill") },
              { ...coachFor("tracker-intro.complete") },
            ])
          )}
        >
          {@render pill(instance)}
        </div>
      {:else}
        {@render pill(instance)}
      {/if}
    {/each}
    {#each fallbacks as fallback (fallback.kind)}
      <LegacyAgePill {fallback} {now} {onCreateTracker} />
    {/each}
  </div>
{/if}
