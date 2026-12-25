<script lang="ts">
  interface Props {
    /** A switch's time shift. Whole hours count, cut towards zero, as the schedules are read. */
    hours: number;
    id?: string;
  }

  let { hours, id }: Props = $props();

  const whole = $derived(Math.trunc(hours) % 24);
  const start = $derived(`${String((6 + whole + 24) % 24).padStart(2, "0")}:00`);
</script>

{#if whole !== 0}
  <p {id} class="text-xs text-muted-foreground">
    {whole > 0 ? "+" : ""}{whole} h: your 06:00 settings start at {start}
  </p>
{/if}
