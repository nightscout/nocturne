<script lang="ts">
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import { GlucoseValueIndicator } from "#lib/components/shared/index.js";
  import { getGlucoseTileVariant } from "#lib/utils/glucose-status.js";
  import { measuredMgdl, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import { getReadState, isShownAsCurrent } from "./read-state.js";

  interface Props {
    person: TenantOverviewItem;
    size: "xs" | "sm" | "lg";
  }

  const { person, size }: Props = $props();

  const read = getReadState();
  const mgdl = $derived(measuredMgdl(person.latest?.mgdl));
</script>

{#if mgdl !== null}
  <GlucoseValueIndicator
    displayValue={shownGlucose(mgdl, person.latest?.outsideSensorRange)}
    variant={getGlucoseTileVariant(person.status)}
    isStale={!isShownAsCurrent(person, read)}
    isDisconnected={read.disconnected}
    {size}
  />
{:else}
  <GlucoseValueIndicator displayValue="—" variant="neutral" {size} />
{/if}
