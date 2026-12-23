<script lang="ts">
  import PumpValuePill from "./PumpValuePill.svelte";

  interface LinkBatteryPillProps {
    /** Battery voltage of the radio link between the uploader and the pump, in volts. */
    voltage: number;
    /** When the pump last reported, null when that is not known. */
    lastSyncMills: number | null;
  }

  let { voltage, lastSyncMills }: LinkBatteryPillProps = $props();

  const display = $derived(`${voltage.toFixed(2)} V`);
</script>

<PumpValuePill value={display} label="Link" {lastSyncMills} />
