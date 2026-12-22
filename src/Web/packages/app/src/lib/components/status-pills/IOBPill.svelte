<script lang="ts">
  import { formatInsulinDisplay, time } from "#lib/utils/formatting.js";
  import StatusPill from "./StatusPill.svelte";
  import type { IOBPillData, PillInfoItem } from "#lib/types/status-pills.js";

  interface IOBPillProps {
    data: IOBPillData | null;
    /** The server has no IOB because no insulin action time is set, so the pill gives that reason. */
    noInsulinActionTime?: boolean;
  }

  let { data, noInsulinActionTime = false }: IOBPillProps = $props();

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) {
      return noInsulinActionTime
        ? [
            {
              label: "No insulin action time",
              value:
                "Set a rapid-acting insulin and its action time in Devices to see insulin on board.",
            },
          ]
        : [];
    }

    const items: PillInfoItem[] = [];

    // Last bolus info
    if (data.lastBolus) {
      const when = time(data.lastBolus.mills);
      const amount = `${formatInsulinDisplay(data.lastBolus.insulin)}U`;
      items.push({ label: "Last bolus", value: `${amount} @ ${when}` });
    }

    // Basal IOB
    if (data.basalIob != null) {
      items.push({ label: "Basal IOB", value: `${data.basalIob.toFixed(2)}U` });
    }

    // Source information
    if (data.source) {
      items.push({ label: "Source", value: data.source });
    }

    if (data.device) {
      items.push({ label: "Device", value: data.device });
    }

    return items;
  });

  const display = $derived(data?.display ?? (noInsulinActionTime ? "--" : "---U"));
</script>

<StatusPill value={display} label="IOB" {info} />
