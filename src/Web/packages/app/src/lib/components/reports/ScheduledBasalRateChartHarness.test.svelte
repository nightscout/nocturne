<script lang="ts">
  import type { ComponentProps } from "svelte";
  import ScheduledBasalRateChart from "./ScheduledBasalRateChart.svelte";

  let props: ComponentProps<typeof ScheduledBasalRateChart> = $props();
</script>

<div style:width="600px" style:height="100px">
  <ScheduledBasalRateChart {...props} />
</div>
