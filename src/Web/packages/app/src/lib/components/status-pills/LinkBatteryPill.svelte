<script lang="ts">
  import PumpValuePill from "./PumpValuePill.svelte";

  interface LinkBatteryPillProps {
    /** Battery voltage of the radio link between the uploader and the pump, in volts. */
    voltage: number;
    /** When the value was true, null when that is not known. */
    atMills: number | null;
  }

  let { voltage, atMills }: LinkBatteryPillProps = $props();

  const display = $derived(`${voltage.toFixed(2)} V`);
</script>

<PumpValuePill value={display} label="Link" {atMills} />
