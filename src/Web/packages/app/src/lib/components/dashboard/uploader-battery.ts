import type { CurrentBatteryStatus } from "@nocturne/api-client";
import BatteryCharging from "@lucide/svelte/icons/battery-charging";
import BatteryFull from "@lucide/svelte/icons/battery-full";
import BatteryLow from "@lucide/svelte/icons/battery-low";
import BatteryMedium from "@lucide/svelte/icons/battery-medium";
import BatteryWarning from "@lucide/svelte/icons/battery-warning";
import { typedPercent } from "#lib/utils/formatting.js";

export function batteryIcon(level: number | undefined) {
  if (!level) return BatteryWarning;
  if (level >= 95) return BatteryFull;
  if (level >= 50) return BatteryMedium;
  if (level >= 25) return BatteryLow;
  return BatteryWarning;
}

/** The uploader battery as a surface shows it, or null when no uploader reports one. */
export function uploaderBattery(status: CurrentBatteryStatus | null | undefined) {
  if (!status?.min || Object.keys(status.devices ?? {}).length === 0) return null;
  const text = status.min.battery != null ? typedPercent(status.min.battery) : status.display;
  if (!text) return null;
  return {
    text,
    icon: status.min.isCharging ? BatteryCharging : batteryIcon(status.level),
    /** The server's word for it, never judged from the percentage here. */
    low: status.status === "warn" || status.status === "urgent",
  };
}

export type UploaderBattery = NonNullable<ReturnType<typeof uploaderBattery>>;
