<!--
  Says under a chart that its insulin and carbs are left out for the viewer's access. Only they are named: an empty
  row of them reads as "none was given".
-->
<script lang="ts">
  import type { ChartDataView } from "@nocturne/charts";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { insulinAndCarbs } from "#lib/utils/access-text.svelte.js";

  const { view }: { view: Pick<ChartDataView, "withheldCategories"> } = $props();
</script>

{#if view.withheldCategories.includes("treatments.read")}
  <NotAvailable parts={insulinAndCarbs()} class="py-1" />
{/if}
