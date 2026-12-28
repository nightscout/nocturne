<script lang="ts">
  /**
   * The dashboard's glucose chart over a fixed window, for report pages that show one stretch of
   * time in detail: a night on Compression lows, a day on Erroneous readings.
   */
  import type { ComponentProps } from "svelte";
  import ReportGlucoseChartPlot from "./ReportGlucoseChartPlot.svelte";

  let rest: ComponentProps<typeof ReportGlucoseChartPlot> = $props();
</script>

{#key rest.from.getTime() + "-" + rest.to.getTime()}
  <ReportGlucoseChartPlot {...rest} />
{/key}
