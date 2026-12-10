<script lang="ts">
  interface Props {
    /**
     * What the chart shows, for a screen reader: its subject, period, units and
     * any figures the page already holds. A span, so it may sit inside a button.
     */
    text: string;
  }

  let { text }: Props = $props();
</script>

<span class="sr-only" data-testid="chart-summary">{text}</span>
