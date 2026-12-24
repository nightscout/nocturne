<script lang="ts">
  import { formatNumber } from "#lib/utils/formatting.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    /** Hours that no basal schedule covers, as the API gives them with a basal total. */
    hours: number | undefined;
    /** Hours left to a basal schedule that is not shared with this viewer, as the API gives them. */
    withheldHours: number | undefined;
    class?: string;
  }

  let { hours = 0, withheldHours = 0, class: className }: Props = $props();
</script>

<!-- A basal total leaves this time out, so it is printed with the total. -->
{#if hours > 0}
  <p class={cn("m-0 text-xs text-muted-foreground", className)}>
    Basal schedule missing for {formatNumber(hours)} h
  </p>
{/if}
{#if withheldHours > 0}
  <p class={cn("m-0 text-xs text-muted-foreground", className)}>
    The basal schedule is not shared. This total does not include the basal of
    {formatNumber(withheldHours)} h.
  </p>
{/if}
