<!--
  The dashboard's way in to the year in review. It asks whether a review is open only once the page
  is idle, and asks for the dismissals only while one is.
-->
<script lang="ts">
  import { page } from "$app/state";
  import { getAvailability } from "#lib/api/generated/wrappeds.generated.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { whenIdle } from "#lib/utils/when-idle.js";
  import WrappedEntryPrompt from "./WrappedEntryPrompt.svelte";

  const allowed = satisfiesScope(page.data.effectivePermissions ?? [], "reports.read");

  let idle = $state(false);
  $effect(() => {
    if (!allowed) return;
    return whenIdle(() => (idle = true));
  });

  const availabilityQuery = $derived(idle ? getAvailability() : null);
  const availability = $derived(availabilityQuery?.current);
  const year = $derived(availability?.available && availability.year ? availability.year : null);
</script>

{#if year}
  <WrappedEntryPrompt {year} final={availability?.final ?? false} />
{/if}
