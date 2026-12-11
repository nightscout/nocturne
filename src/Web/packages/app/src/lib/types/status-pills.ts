/**
 * Status Pills UI Types
 *
 * UI-specific types for displaying status information in pill format. Data types (DeviceStatus,
 * Bolus, CarbIntake, DeviceEvent, Profile, etc.) come from the backend via the generated API client
 * in #lib/api.
 *
 * @see #lib/api for backend types: DeviceStatus, LoopStatus, PumpStatus,
 *      OpenApsStatus, LoopIob, LoopCob, Bolus, CarbIntake, DeviceEvent, Profile, etc.
 */

import type { V4BasalInjectionStatus } from "@nocturne/api-client";

/**
 * Alert levels for visual styling of pills Maps to Nightscout's severity levels: none, info, warn,
 * urgent
 */
export type AlertLevel = "none" | "info" | "warn" | "urgent";

/** Key-value item displayed in pill popover */
export interface PillInfoItem {
  label: string;
  value: string | number;
  /** Bold text shown before the value */
  lead?: string;
  tone?: "destructive";
}

/** Base display properties for all status pills Contains only UI-specific properties, not data */
export interface PillDisplayProps {
  /** Formatted display value shown in the pill */
  display: string;
  /** Label for the pill (IOB, COB, etc.) */
  label: string;
  /** Array of info items for popover */
  info: PillInfoItem[];
  /** Alert level for styling */
  level: AlertLevel;
  /** Whether the data is stale/outdated */
  isStale?: boolean;
  /** Timestamp when data was last updated (milliseconds) */
  lastUpdated?: number;
}

/** IOB pill display data */
export interface IOBPillData extends PillDisplayProps {
  /** Current IOB value in units */
  iob: number;
  /** Basal IOB component */
  basalIob?: number;
  /** Insulin activity */
  activity?: number;
  /** Source of IOB data */
  source?: string;
  /** Device providing the data */
  device?: string;
  /** Last bolus info */
  lastBolus?: {
    mills: number;
    insulin: number;
    notes?: string;
  };
}

/** COB pill display data */
export interface COBPillData extends PillDisplayProps {
  /** Current COB value in grams */
  cob: number;
  /** Source of COB data */
  source?: string;
  /** Last carbs info */
  lastCarbs?: {
    mills: number;
    carbs: number;
    food?: string;
    notes?: string;
  };
}

/** Basal pill display data */
export interface BasalPillData extends PillDisplayProps {
  /** Current total basal rate */
  totalBasal: number;
  /** Scheduled basal rate */
  scheduledBasal: number;
  /** Whether a temp basal is active */
  isTempBasal: boolean;
  /** Whether combo bolus is affecting basal */
  isComboActive: boolean;
  /** Active profile name */
  activeProfile?: string;
  /** The last long-acting dose, shown in place of a rate when no device reports one */
  injection?: V4BasalInjectionStatus;
  /** Temp basal details */
  tempBasal?: {
    rate?: number;
    percent?: number;
    duration: number;
    remaining: number;
    startTime: number;
  };
}

/** Loop status display codes */
export type LoopStatusCode = "enacted" | "recommendation" | "looping" | "warning" | "error";

/** The loop status codes by name, for a component that also shows a translated word for the status. */
export const LoopStatus = {
  Enacted: "enacted",
  Recommendation: "recommendation",
  Looping: "looping",
  Warning: "warning",
  Error: "error",
} as const satisfies Record<string, LoopStatusCode>;

/** Loop pill display data */
export interface LoopPillData extends PillDisplayProps {
  /** Status code */
  status: LoopStatusCode;
  /** Status symbol for display */
  symbol: string;
  /** Last loop timestamp */
  lastLoopTime?: number;
  /** Last successful loop timestamp */
  lastOkTime?: number;
  /** Loop name (Loop, OpenAPS, etc.) */
  loopName?: string;
  /** Eventual BG prediction */
  eventualBG?: number;
  /** IOB from loop */
  iob?: number;
  /** COB from loop */
  cob?: number;
  /** Failure reason if error */
  failureReason?: string;
  /** Last enacted action */
  lastEnacted?: {
    time: number;
    type: "temp_basal" | "bolus" | "cancel";
    rate?: number;
    duration?: number;
    bolusVolume?: number;
    reason?: string;
  };
}

/** All possible pill types as a union */
export type PillType = "iob" | "cob" | "basal" | "loop" | "pump" | "upbat";

/** Configuration for status pills thresholds and display options */
export interface StatusPillsConfig {
  /** Enabled pills in order */
  enabledPills: PillType[];
  /** COB configuration */
  cob?: {
    /** Recency threshold in minutes */
    recencyThreshold?: number;
  };
  /** IOB configuration */
  iob?: {
    /** Recency threshold in minutes */
    recencyThreshold?: number;
  };
  /** Loop configuration */
  loop?: {
    /** Minutes until warning */
    warnThreshold?: number;
    /** Minutes until urgent */
    urgentThreshold?: number;
    /** Enable alerts */
    enableAlerts?: boolean;
  };
}

/** Default configuration values (matching Nightscout defaults) */
export const DEFAULT_PILLS_CONFIG: StatusPillsConfig = {
  enabledPills: ["iob", "cob", "basal", "loop"],
  cob: {
    recencyThreshold: 30,
  },
  iob: {
    recencyThreshold: 30,
  },
  loop: {
    warnThreshold: 30,
    urgentThreshold: 60,
    enableAlerts: false,
  },
};
