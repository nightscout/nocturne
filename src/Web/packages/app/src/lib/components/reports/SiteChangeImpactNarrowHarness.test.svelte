<script lang="ts">
  import type { SiteChangeImpactAnalysis } from "#lib/api/index.js";
  import SiteChangeImpactChart from "./SiteChangeImpactChart.svelte";

  let {
    analysis,
    width,
    canReadSiteChanges,
  }: { analysis: SiteChangeImpactAnalysis; width: number; canReadSiteChanges?: boolean } = $props();
</script>

<div class="w-(--harness-w)" style:--harness-w="{width}px">
  <SiteChangeImpactChart {analysis} {canReadSiteChanges} />
</div>
