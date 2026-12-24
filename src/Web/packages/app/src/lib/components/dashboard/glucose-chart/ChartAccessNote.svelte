<!-- Names the rows of a chart that are empty because the viewer's access leaves them out. -->
<script lang="ts">
  import type { ChartDataView, LegendState } from "@nocturne/charts";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import type { DataCategoryScope } from "#lib/components/members/data-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { readScopeName } from "#lib/constants/scope-labels.svelte.js";
  import { glucoseChartLabels } from "./chart-labels.svelte";

  interface Props {
    /** The categories the chart draws rows from, beside the lanes its legend shows. */
    draws: readonly DataCategoryScope[];
    /** The lanes shown, which a chart without a legend has none of. */
    legend?: LegendState;
    view: Pick<ChartDataView, "withheldCategories" | "stateSpansWithheld">;
  }

  const { draws, legend, view }: Props = $props();

  const parts = $derived.by(() => {
    const left = (scope: DataCategoryScope) => view.withheldCategories.includes(scope);
    const categories: DataCategoryScope[] = [
      ...draws,
      ...(legend?.profileSpans ? (["therapy.read"] as const) : []),
      ...(legend?.activitySpans ? (["sleep.read"] as const) : []),
    ];
    // A lane is named only where its whole category is not.
    const spans = legend && view.stateSpansWithheld;
    return [
      ...categories.filter(left).map(readScopeName),
      ...(spans && !left("treatments.read") ? [entryCategoryName("temporaryTarget")] : []),
      ...(spans && !left("treatments.read") && legend.overrideSpans
        ? [entryCategoryName("override")]
        : []),
      ...(spans && !left("devices.read") && legend.pumpModes
        ? [glucoseChartLabels().pumpMode]
        : []),
    ];
  });
</script>

{#if parts.length > 0}
  <NotAvailable {parts} class="py-1" />
{/if}
