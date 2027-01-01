<script lang="ts">
  import type { ComponentProps } from "svelte";
  import ScheduledBasalRateChart from "./ScheduledBasalRateChart.svelte";

  let chartProps: ComponentProps<typeof ScheduledBasalRateChart> = $props();
</script>

<div class="h-24 w-[600px]">
  <ScheduledBasalRateChart {...chartProps} />
</div>
