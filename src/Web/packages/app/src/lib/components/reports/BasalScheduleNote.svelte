<script lang="ts">
  import { formatNumber } from "#lib/utils/formatting.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    /** Hours that no basal schedule covers, as the API gives them with a basal total. */
    hours: number | undefined;
    class?: string;
  }

  let { hours = 0, class: className }: Props = $props();
</script>

<!-- A basal total leaves this time out, so it is printed with the total. -->
{#if hours > 0}
  <p class={cn("m-0 text-xs text-muted-foreground", className)}>
    Basal schedule missing for {formatNumber(hours)} h
  </p>
{/if}
