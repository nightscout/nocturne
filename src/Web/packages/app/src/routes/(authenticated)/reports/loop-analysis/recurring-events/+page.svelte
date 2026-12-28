<script lang="ts">
  import { getRecurringEvents } from "#lib/api/generated/loopAnalysis.generated.remote.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { getLoopAnalysis } from "#lib/components/reports/loop-analysis/loop-analysis-context.svelte.js";
  import PageBodyLoading from "#lib/components/reports/loop-analysis/PageBodyLoading.svelte";
  import RecurringEventsBody from "#lib/components/reports/loop-analysis/RecurringEventsBody.svelte";

  const analysis = getLoopAnalysis();
  const read = analysis.sent.over("getRecurringEvents", getRecurringEvents);
  const resource = contextResource(() => read(analysis.query), {
    errorTitle: "Cannot load the recurring events",
  });
</script>

{#if resource.current}
  <RecurringEventsBody response={resource.current} />
{:else}
  <PageBodyLoading />
{/if}
