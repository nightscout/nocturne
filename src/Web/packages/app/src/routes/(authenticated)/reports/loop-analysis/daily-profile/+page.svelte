<script lang="ts">
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { resolve } from "$app/paths";
  import { getDailyProfile } from "#lib/api/generated/loopAnalysis.generated.remote.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { getLoopAnalysis } from "#lib/components/reports/loop-analysis/loop-analysis-context.svelte.js";
  import PageBodyLoading from "#lib/components/reports/loop-analysis/PageBodyLoading.svelte";
  import DailyProfileBody from "#lib/components/reports/loop-analysis/DailyProfileBody.svelte";

  const analysis = getLoopAnalysis();
  const read = analysis.sent.over("getDailyProfile", getDailyProfile);
  const resource = contextResource(() => read(analysis.query), {
    errorTitle: "Cannot load the daily profile",
  });

  /** The Insulin Delivery report over the same range. */
  const insulinDeliveryHref = $derived.by(() => {
    const range = new URLSearchParams(
      ["days", "from", "to", "isDefault"].flatMap((name) => {
        const value = shownAddress().searchParams.get(name);
        return value == null ? [] : [[name, value]];
      })
    );

    return resolve(`reports/insulin-delivery?${range.toString()}`);
  });
</script>

{#if resource.current}
  <DailyProfileBody response={resource.current} {insulinDeliveryHref} />
{:else}
  <PageBodyLoading />
{/if}
