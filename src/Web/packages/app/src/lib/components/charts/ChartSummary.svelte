<script lang="ts">
  interface Props {
    /**
     * What the chart shows, for a screen reader: its subject, period, units and
     * any figures the page already holds.
     */
    text: string;
  }

  let { text }: Props = $props();
</script>

<p class="sr-only" data-testid="chart-summary">{text}</p>
