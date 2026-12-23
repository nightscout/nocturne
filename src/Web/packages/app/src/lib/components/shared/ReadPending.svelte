<script lang="ts">
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
</script>

<!-- Stands in for a compact EmptyState or a short list until the first read says which it is. -->
<div role="status" aria-label="Loading" class="space-y-2 px-4 py-3">
  <Skeleton class="h-4 w-full" />
  <Skeleton class="h-4 w-2/3" />
</div>
