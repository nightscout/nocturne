<script lang="ts">
  import { page } from "$app/state";
  import { formatInsulinDisplay, time } from "#lib/utils/formatting.js";
  import { readGapText } from "#lib/utils/read-gap-text.svelte.js";
  import StatusPill from "./StatusPill.svelte";
  import { missingSettingInfo } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { extendedBolusCountedWholeText } from "#lib/utils/extended-bolus-text.svelte.js";
  import type { MissingTherapySetting } from "@nocturne/charts";
  import type { IOBPillData, PillInfoItem } from "#lib/types/status-pills.js";

  interface IOBPillProps {
    data: IOBPillData | null;
    /** The server has no IOB because these settings are missing, so the pill names them. */
    iobMissingSettings?: readonly MissingTherapySetting[];
  }

  let { data, iobMissingSettings = [] }: IOBPillProps = $props();

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) {
      return missingSettingInfo(iobMissingSettings, page.data.effectivePermissions, undefined);
    }

    const items: PillInfoItem[] = [];

    // Last bolus info
    if (data.lastBolus === null) {
      items.push({ label: "Last bolus", value: readGapText() });
    } else if (data.lastBolus === "pending") {
      items.push({ label: "Last bolus", value: "Loading…" });
    } else if (data.lastBolus) {
      const when = time(data.lastBolus.mills);
      const amount = `${formatInsulinDisplay(data.lastBolus.insulin)}U`;
      items.push({ label: "Last bolus", value: `${amount} @ ${when}` });
    }

    // Basal IOB
    if (data.basalIob != null) {
      items.push({ label: "Basal IOB", value: `${data.basalIob.toFixed(2)}U` });
    }

    if (data.extendedBolusCountedWhole) {
      items.push({ label: "Extended bolus", value: extendedBolusCountedWholeText() });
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

  const display = $derived(data?.display ?? (iobMissingSettings.length > 0 ? "--" : "---U"));
</script>

<StatusPill value={display} label="IOB" {info} />
