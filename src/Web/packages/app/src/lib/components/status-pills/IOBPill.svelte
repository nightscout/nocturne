<script lang="ts">
  import { formatInsulinDisplay, time } from "#lib/utils/formatting.js";
  import StatusPill from "./StatusPill.svelte";
  import type {
    IOBPillData,
    PillInfoItem,
    AlertLevel,
  } from "#lib/types/status-pills.js";

  interface IOBPillProps {
    data: IOBPillData | null;
    units?: string;
    /**
     * The server has no IOB because no insulin action time is set, so the pill
     * gives that reason.
     */
    noInsulinActionTime?: boolean;
  }

  let {
    data,
    units = "mmol/L",
    noInsulinActionTime = false,
  }: IOBPillProps = $props();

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

      if (data.lastBolus.notes) {
        items.push({ label: "Notes", value: data.lastBolus.notes });
      }
    }

    // Basal IOB
    if (data.basalIob != null) {
      items.push({ label: "Basal IOB", value: `${data.basalIob.toFixed(2)}U` });
    }

    // Activity (insulin impact on BG)
    if (data.activity != null && data.activity !== 0) {
      const activityDisplay = data.activity.toFixed(4);
      items.push({
        label: "Activity",
        value: `${activityDisplay} ${units}/5min`,
      });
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

  const level = $derived<AlertLevel>(data?.level ?? "none");
  const display = $derived(
    data?.display ?? (noInsulinActionTime ? "--" : "---U")
  );
  const isStale = $derived(data?.isStale ?? false);
</script>

<StatusPill value={display} label="IOB" {info} {level} {isStale} />
