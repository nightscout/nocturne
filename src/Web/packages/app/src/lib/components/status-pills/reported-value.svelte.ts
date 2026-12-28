// A .svelte.ts module so wuchale extracts its strings; it holds no runes.
import { PUMP_SYNC_STALE_MS } from "@nocturne/charts/core";
import { relativeAge } from "#lib/utils/formatting.js";

/** How old a device's last known value is, and whether it is too old to show without its age. */
export interface ReportedAge {
  isStale: boolean;
  age: string;
}

/**
 * The age of a value a device reported at `atMills`, null when that is not known, by the server's
 * clock (`serverTime`).
 */
export function reportedAge(atMills: number | null, now: number): ReportedAge {
  // @wc-include
  const fallback = "age unknown";
  return {
    isStale: atMills === null || now - atMills > PUMP_SYNC_STALE_MS,
    age: relativeAge(atMills, { now, fallback }),
  };
}

/** A device's last known value, followed by its age once it is no longer current. */
export function withReportedAge(value: string, { isStale, age }: ReportedAge): string {
  return isStale ? `${value} · ${age}` : value;
}
