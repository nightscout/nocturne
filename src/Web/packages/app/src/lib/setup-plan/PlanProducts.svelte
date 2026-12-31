<script lang="ts">
  import { Badge } from "#lib/components/ui/badge/index.js";
  import type { PlanProductId } from "#lib/constants/setup-plan.js";
  import { planProductName } from "./plan-meaning.svelte.js";

  const { ids }: { ids: readonly PlanProductId[] } = $props();
</script>

<ul class="flex flex-wrap gap-1.5">
  {#each ids as id (id)}
    <li><Badge variant="secondary">{planProductName(id)}</Badge></li>
  {/each}
</ul>
