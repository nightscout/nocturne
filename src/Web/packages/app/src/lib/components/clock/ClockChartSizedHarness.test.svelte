<script lang="ts">
  import type { ComponentProps } from "svelte";
  import ClockChart from "./ClockChart.svelte";

  let chartProps: ComponentProps<typeof ClockChart> = $props();
</script>

<div class="h-[300px] w-[600px]" data-testid="clock-chart-box">
  <ClockChart {...chartProps} />
</div>
