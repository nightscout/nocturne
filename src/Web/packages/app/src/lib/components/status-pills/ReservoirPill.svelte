<script lang="ts">
  import PumpValuePill from "./PumpValuePill.svelte";

  interface ReservoirPillProps {
    /** Insulin remaining in the pump reservoir, in units. */
    reservoir: number;
    /** When the pump last reported, null when that is not known. */
    lastSyncMills: number | null;
  }

  let { reservoir, lastSyncMills }: ReservoirPillProps = $props();

  const display = $derived(`${reservoir.toFixed(1)} U`);
</script>

<PumpValuePill value={display} label="Reservoir level" {lastSyncMills} />
