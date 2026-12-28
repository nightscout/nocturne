<script lang="ts">
  import { page } from "$app/state";
  import { formatCarbDisplay, formatLocale } from "#lib/utils/formatting.js";
  import { readGapText } from "#lib/utils/read-gap-text.svelte.js";
  import StatusPill from "./StatusPill.svelte";
  import { missingSettingInfo } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";
  import type { MissingTherapySetting } from "@nocturne/charts";
  import type { COBPillData, PillInfoItem } from "#lib/types/status-pills.js";

  interface COBPillProps {
    data: COBPillData | null;
    /** The server has no COB because these settings are missing, so the pill names them. */
    cobMissingSettings?: readonly MissingTherapySetting[];
  }

  let { data, cobMissingSettings = [] }: COBPillProps = $props();

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) {
      const granted = page.data.effectivePermissions;
      return missingSettingInfo(
        cobMissingSettings,
        granted,
        activeProfileManager(cobMissingSettings, granted)
      );
    }

    const items: PillInfoItem[] = [];

    // Last carbs info
    if (data.lastCarbs === null) {
      items.push({ label: "Last carbs", value: readGapText() });
    } else if (data.lastCarbs === "pending") {
      items.push({ label: "Last carbs", value: "Loading…" });
    } else if (data.lastCarbs) {
      const when = new Date(data.lastCarbs.mills);
      const timeStr = when.toLocaleString(formatLocale(), {
        month: "short",
        day: "numeric",
        hour: "2-digit",
        minute: "2-digit",
      });
      const amount = `${formatCarbDisplay(data.lastCarbs.carbs)}g`;
      items.push({ label: "Last carbs", value: `${amount} @ ${timeStr}` });
    }

    // Source
    if (data.source) {
      items.push({ label: "Source", value: data.source });
    }

    return items;
  });

  const display = $derived(data?.display ?? (cobMissingSettings.length > 0 ? "--" : "---g"));
</script>

<StatusPill value={display} label="COB" {info} />
