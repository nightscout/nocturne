<script lang="ts">
  /**
   * The period a report chart's brush selects, and, while it can change, how to
   * change it.
   */
  import { time } from "#lib/utils/formatting.js";

  interface Props {
    domain: [Date, Date];
    label: string;
    /** True while the chart's handles move the period. */
    adjustable: boolean;
    class?: string;
  }

  let { domain, label, adjustable, class: className }: Props = $props();
</script>

<div class={className}>
  <p class="text-sm text-muted-foreground">{label}</p>
  <p class="font-medium tabular-nums">{time(domain[0])} - {time(domain[1])}</p>
  {#if adjustable}
    <p class="text-sm text-muted-foreground print:hidden">
      Drag the handles on the chart to adjust
    </p>
  {/if}
</div>
