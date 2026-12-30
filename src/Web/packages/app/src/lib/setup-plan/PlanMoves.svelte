<script lang="ts">
  import type { PlanProductId } from "#lib/constants/setup-plan.js";
  import { formatList } from "#lib/utils/formatting.js";
  import { planProductName } from "./plan-meaning.svelte.js";

  const { ids }: { ids: readonly PlanProductId[] } = $props();
</script>

Move {formatList(ids.map(planProductName))} with the guide. The people who look at Nightscout move
first.
