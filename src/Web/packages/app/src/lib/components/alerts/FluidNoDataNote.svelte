<script lang="ts">
  import Info from "@lucide/svelte/icons/info";
  import { getFluidIntakes } from "#lib/api/generated/fluidIntakes.generated.remote.js";
  import { held } from "#lib/api/held-query.svelte.js";

  // The newest fluid record; undefined while it loads or when the person cannot read fluid.
  const latest = $derived(held(getFluidIntakes({ count: 1 })).current);
</script>

{#if latest !== undefined && latest.length === 0}
  <p
    class="flex w-full items-center gap-1.5 text-xs text-muted-foreground"
    data-testid="fluid-no-data"
  >
    <Info class="size-3.5 shrink-0" />
    There are no fluid records. This condition is not true until you record fluid.
  </p>
{/if}
