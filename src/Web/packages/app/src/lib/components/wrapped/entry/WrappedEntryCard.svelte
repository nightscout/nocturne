<!--
  The dashboard's way in to the year in review. It asks whether a review is open only once the page
  is idle, and asks for the dismissals only while one is.
-->
<script lang="ts">
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { openWrapped } from "./availability.svelte.js";
  import WrappedEntryPrompt from "./WrappedEntryPrompt.svelte";

  const allowed = satisfiesScope(page.data.effectivePermissions ?? [], "reports.read");
  const wrapped = openWrapped(() => allowed);
</script>

{#if wrapped.year}
  <WrappedEntryPrompt year={wrapped.year} final={wrapped.final} />
{/if}
