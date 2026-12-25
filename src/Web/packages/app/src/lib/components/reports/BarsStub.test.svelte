<!-- Stands in for layerchart's Bars: it prints the days it was given, so a test can read which are marked. -->
<script lang="ts">
  let { data }: { data: { day: string }[] } = $props();
</script>

<span data-testid="bars">{data.map((row) => row.day).join(",")}</span>
