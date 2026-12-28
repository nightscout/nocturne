<!-- Stands in for TimeInRangeTrendChart: it prints the bar size and the days it was given. -->
<script lang="ts">
  import type { TimeInRangeTrendBucket, TrendBucketSize } from "#lib/api/index.js";

  let { buckets, bucketSize }: { buckets: TimeInRangeTrendBucket[]; bucketSize: TrendBucketSize } =
    $props();
</script>

<span data-testid="trend-chart">
  {bucketSize}: {buckets.map((bucket) => bucket.firstDay).join(",")}
</span>
