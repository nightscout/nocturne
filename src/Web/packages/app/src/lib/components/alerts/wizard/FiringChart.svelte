<script lang="ts">
  import type { ComponentProps } from "svelte";
  import FiringChartPlot from "./FiringChartPlot.svelte";

  let rest: ComponentProps<typeof FiringChartPlot> = $props();
</script>

<div class="relative rounded-md border bg-background p-1" data-testid="alert-firing-chart">
  {#key rest.at.getTime()}
    <FiringChartPlot {...rest} />
  {/key}
</div>
