<script lang="ts">
  import PumpValuePill from "./PumpValuePill.svelte";

  interface ReservoirPillProps {
    /** Insulin remaining in the pump reservoir, in units. */
    reservoir: number;
    /** When the value was true, null when that is not known. */
    atMills: number | null;
  }

  let { reservoir, atMills }: ReservoirPillProps = $props();

  const display = $derived(`${reservoir.toFixed(1)} U`);
</script>

<PumpValuePill value={display} label="Reservoir level" {atMills} />
