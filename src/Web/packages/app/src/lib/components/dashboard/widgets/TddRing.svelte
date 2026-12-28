<script lang="ts">
  import { PieChart } from "layerchart";

  const { segments }: { segments: { key: string; value: number; color: string }[] } = $props();
</script>

<PieChart
  data={segments}
  key="key"
  value="value"
  cRange={segments.map((s) => s.color)}
  innerRadius={-10}
  cornerRadius={2}
  padAngle={0.02}
/>
