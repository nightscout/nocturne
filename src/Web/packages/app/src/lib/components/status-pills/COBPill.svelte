<script lang="ts">
  import { formatCarbDisplay, formatLocale } from "#lib/utils/formatting.js";
  import StatusPill from "./StatusPill.svelte";
  import { missingTherapySettingCopy } from "#lib/utils/missing-therapy-setting.js";
  import type { MissingTherapySetting } from "@nocturne/charts";
  import type {
    COBPillData,
    PillInfoItem,
    AlertLevel,
  } from "#lib/types/status-pills.js";

  interface COBPillProps {
    data: COBPillData | null;
    /**
     * The server has no COB because these settings are missing, so the pill
     * names them.
     */
    cobMissingSettings?: readonly MissingTherapySetting[];
  }

  let { data, cobMissingSettings = [] }: COBPillProps = $props();

  /** Build info items for the popover */
  const info = $derived.by((): PillInfoItem[] => {
    if (!data) {
      return cobMissingSettings.map((setting) => {
        const { label, help } = missingTherapySettingCopy(setting);
        return { label, value: help };
      });
    }

    const items: PillInfoItem[] = [];

    // Last carbs info
    if (data.lastCarbs) {
      const when = new Date(data.lastCarbs.mills);
      const timeStr = when.toLocaleString(formatLocale(), {
        month: "short",
        day: "numeric",
        hour: "2-digit",
        minute: "2-digit",
      });
      const amount = `${formatCarbDisplay(data.lastCarbs.carbs)}g`;
      items.push({ label: "Last carbs", value: `${amount} @ ${timeStr}` });

      // Food description if available
      if (data.lastCarbs.food) {
        items.push({ label: "Food", value: data.lastCarbs.food });
      }

      // Notes if available
      if (data.lastCarbs.notes) {
        items.push({ label: "Notes", value: data.lastCarbs.notes });
      }
    }

    // Source
    if (data.source) {
      items.push({ label: "Source", value: data.source });
    }

    return items;
  });

  const level = $derived<AlertLevel>(data?.level ?? "none");
  const display = $derived(
    data?.display ?? (cobMissingSettings.length > 0 ? "--" : "---g")
  );
  const isStale = $derived(data?.isStale ?? false);
</script>

<StatusPill value={display} label="COB" {info} {level} {isStale} />
