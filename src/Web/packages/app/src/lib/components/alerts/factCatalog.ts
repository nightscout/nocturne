import type { ConditionKind } from "./types";

/**
 * Leaf condition kinds — every {@link ConditionKind} that is _not_ a structural wrapper
 * (`composite`/`not`/`sustained`). Leaves are what the picker offers directly; structural wrappers
 * are added via the per-row action menu.
 */
export type LeafKind = Exclude<ConditionKind, "composite" | "not" | "sustained">;

/**
 * Visual grouping shown in the leaf picker. Determines section ordering and the badge tint applied
 * to each fact's icon.
 */
export type FactGroup =
  | "glucose"
  | "insulin"
  | "carbs"
  | "fluid"
  | "device"
  | "behaviour"
  | "state"
  | "time"
  | "alert";

export interface FactDef {
  kind: LeafKind;
  group: FactGroup;
  /** Lucide icon name. Resolved by the row component to a Lucide glyph. */
  icon: LucideIconName;
}

/**
 * Lucide icon names referenced by {@link FactDef}. Keep this union narrow so unknown names trip the
 * type checker rather than silently rendering nothing.
 */
export type LucideIconName =
  | "droplet"
  | "trending-up"
  | "syringe"
  | "apple"
  | "clock"
  | "alert-triangle"
  | "battery"
  | "battery-low"
  | "smartphone"
  | "fuel"
  | "rotate-ccw"
  | "wifi-off"
  | "pause-circle"
  | "wand-2"
  | "chart-line"
  | "activity"
  | "bell"
  | "bell-off"
  | "calendar-clock"
  | "calendar-days"
  | "moon"
  | "timer"
  | "glass-water";

/** Authoritative leaf-fact catalogue. Order within each group is the order shown in the picker. */
export const LEAF_FACTS: readonly FactDef[] = [
  // Glucose
  { kind: "threshold", group: "glucose", icon: "droplet" },
  { kind: "glucose_bucket", group: "glucose", icon: "chart-line" },
  { kind: "predicted", group: "glucose", icon: "trending-up" },
  { kind: "eventual_glucose", group: "glucose", icon: "trending-up" },
  { kind: "rate_of_change", group: "glucose", icon: "trending-up" },
  { kind: "glucose_change", group: "glucose", icon: "trending-up" },
  { kind: "glucose_extreme", group: "glucose", icon: "chart-line" },
  { kind: "glucose_count", group: "glucose", icon: "chart-line" },
  { kind: "trend", group: "glucose", icon: "trending-up" },
  { kind: "staleness", group: "glucose", icon: "alert-triangle" },

  // Insulin
  { kind: "iob", group: "insulin", icon: "syringe" },
  { kind: "temp_basal", group: "insulin", icon: "syringe" },
  { kind: "sensitivity_ratio", group: "insulin", icon: "chart-line" },

  // Carbs
  { kind: "cob", group: "carbs", icon: "apple" },
  { kind: "carbs_required", group: "carbs", icon: "apple" },
  { kind: "time_since_last_carb", group: "carbs", icon: "clock" },
  { kind: "time_since_last_bolus", group: "insulin", icon: "clock" },

  // Fluid
  { kind: "time_since_last_fluid", group: "fluid", icon: "glass-water" },

  // Device
  { kind: "reservoir", group: "device", icon: "fuel" },
  { kind: "site_age", group: "device", icon: "calendar-clock" },
  { kind: "sensor_age", group: "device", icon: "calendar-clock" },
  { kind: "tracker_age", group: "device", icon: "timer" },
  { kind: "pump_battery", group: "device", icon: "battery" },
  { kind: "uploader_battery", group: "device", icon: "smartphone" },
  { kind: "transmitter_battery", group: "device", icon: "battery-low" },
  { kind: "loop_stale", group: "device", icon: "wifi-off" },
  { kind: "loop_enaction_stale", group: "device", icon: "rotate-ccw" },
  { kind: "signal_loss", group: "device", icon: "wifi-off" },
  { kind: "sensor_state", group: "device", icon: "activity" },

  // Behaviour
  { kind: "pump_suspended", group: "behaviour", icon: "pause-circle" },
  { kind: "override_active", group: "behaviour", icon: "wand-2" },
  { kind: "do_not_disturb", group: "behaviour", icon: "bell-off" },
  { kind: "pump_state", group: "behaviour", icon: "activity" },

  // State spans
  { kind: "state_span_active", group: "state", icon: "activity" },
  { kind: "sleep_session_active", group: "state", icon: "moon" },

  // Time
  { kind: "time_of_day", group: "time", icon: "clock" },
  { kind: "day_of_week", group: "time", icon: "calendar-days" },

  // Alert
  { kind: "alert_state", group: "alert", icon: "bell" },
];

const FACT_BY_KIND = new Map<LeafKind, FactDef>(LEAF_FACTS.map((f) => [f.kind, f]));

/** Lookup helper — returns `undefined` when the kind is unknown. */
export function getFact(kind: LeafKind): FactDef | undefined {
  return FACT_BY_KIND.get(kind);
}

/** True iff <paramref name="kind"/> is a leaf (i.e. has a corresponding {@link FactDef}). */
export function isLeafKind(kind: ConditionKind): kind is LeafKind {
  return LEAF_FACTS.some((f) => f.kind === kind);
}

/** Ordered list of groups used by the picker. */
export const FACT_GROUP_ORDER: readonly FactGroup[] = [
  "glucose",
  "insulin",
  "carbs",
  "fluid",
  "device",
  "behaviour",
  "state",
  "time",
  "alert",
];

/**
 * Tailwind-class pair used to tint a fact's icon and badge. Kept here so the row component is
 * purely presentational. Note: these are deliberately _not_ the OKLCH domain colours reserved for
 * actual data renders — they're a navigation cue, similar to the brand's "colored icon badge" motif
 * (15% tint plus solid icon).
 */
export const FACT_GROUP_COLOURS: Record<FactGroup, { fg: string; bg: string }> = {
  glucose: { fg: "text-teal-600 dark:text-teal-400", bg: "bg-teal-500/15" },
  insulin: { fg: "text-sky-600 dark:text-sky-400", bg: "bg-sky-500/15" },
  carbs: { fg: "text-orange-600 dark:text-orange-400", bg: "bg-orange-500/15" },
  fluid: { fg: "text-blue-600 dark:text-blue-400", bg: "bg-blue-500/15" },
  device: { fg: "text-violet-600 dark:text-violet-400", bg: "bg-violet-500/15" },
  behaviour: { fg: "text-indigo-600 dark:text-indigo-400", bg: "bg-indigo-500/15" },
  state: { fg: "text-fuchsia-600 dark:text-fuchsia-400", bg: "bg-fuchsia-500/15" },
  time: { fg: "text-muted-foreground", bg: "bg-muted" },
  alert: { fg: "text-rose-600 dark:text-rose-400", bg: "bg-rose-500/15" },
};
