import type { LoopFailureKind, V4BasalInjectionStatus } from "@nocturne/api-client";
import type { AlertLevel as SeverityLevel } from "#lib/utils/severity-style.js";

/** The levels a pill is drawn at; the one set of levels is in `severity-style.ts`. */
export type AlertLevel = Exclude<SeverityLevel, "hazard">;

/** Key-value item displayed in pill popover */
export interface PillInfoItem {
  label: string;
  value: string | number;
  /** Bold text shown before the value */
  lead?: string;
  tone?: "destructive";
  /** Makes the value a link. Already resolved. */
  href?: string;
}

export interface IOBPillData {
  display: string;
  /** Basal part of the IOB, in units; negative below the schedule. */
  basalIob?: number;
  source?: string;
  /** The device that uploaded the IOB. */
  device?: string;
  /**
   * Absent when there was none in the last day, null when a missed read can hide a later one, and
   * "pending" until the first read lands.
   */
  lastBolus?: { mills: number; insulin: number } | "pending" | null;
  /** The IOB counts an extended bolus as given at its start: how it was given is not known. */
  extendedBolusCountedWhole?: boolean;
}

export interface COBPillData {
  display: string;
  source?: string;
  /** See {@link IOBPillData.lastBolus}. */
  lastCarbs?: { mills: number; carbs: number } | "pending" | null;
}

export interface BasalPillData {
  display: string;
  /** The rate the schedule gives now, absent when it is not known. */
  scheduledBasal?: number;
  activeProfile?: string;
  /** The last long-acting dose, shown in place of a rate when no pump reports one */
  injection?: V4BasalInjectionStatus;
  /** Present while the pump is suspended. */
  suspension?: { startTime?: number };
  /** Present while a temp basal runs. `duration` and `remaining` are minutes. */
  tempBasal?: {
    rate: number;
    startTime?: number;
    duration?: number;
    remaining?: number;
  };
}

/** Loop status display codes */
export type LoopStatusCode = "enacted" | "looping" | "warning" | "error";

/** The loop status codes by name, for a component that also shows a translated word for the status. */
export const LoopStatus = {
  Enacted: "enacted",
  Looping: "looping",
  Warning: "warning",
  Error: "error",
} as const satisfies Record<string, LoopStatusCode>;

export interface LoopPillData {
  status: LoopStatusCode;
  level: AlertLevel;
  /** When the newest loop cycle ran. */
  lastLoopTime?: number;
  /** Loop name (Loop, OpenAPS, etc.) */
  loopName?: string;
  eventualBG?: number;
  /** The loop started from a reading past the sensor's range. */
  eventualIsEstimate?: boolean;
  /** The IOB and COB the cycle acted on. */
  iob?: number;
  cob?: number;
  /** How the cycle failed, absent when it did not. */
  failure?: LoopFailureKind;
  /** Why the cycle failed, in the loop's own words, when it gave a reason. */
  failureReason?: string;
  lastEnacted?: {
    time: number;
    type: "temp_basal" | "bolus" | "cancel";
    rate?: number;
    duration?: number;
    bolusVolume?: number;
  };
}
