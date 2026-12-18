/**
 * The server Status field is the only source of truth for classification — never re-derive status
 * from mg/dL values on the frontend.
 */

import { GlucoseStatus } from "@nocturne/api-client";
import { glucoseStatusTileVariant, type GlucoseTileVariant } from "@nocturne/ui/glucose";

export const glucoseStatusStyles: Record<GlucoseStatus, string> = {
  [GlucoseStatus.UrgentLow]: "text-glucose-very-low",
  [GlucoseStatus.Low]: "text-glucose-low",
  [GlucoseStatus.InRange]: "text-glucose-in-range",
  [GlucoseStatus.High]: "text-glucose-high",
  [GlucoseStatus.UrgentHigh]: "text-glucose-very-high",
  [GlucoseStatus.Stale]: "text-muted-foreground",
  [GlucoseStatus.Unknown]: "text-muted-foreground",
};

/**
 * Look a status up in a per-status table, tolerating enum values this client build doesn't know yet
 * (server deployed ahead of the web image) as well as a missing status, by falling back to
 * Unknown.
 */
function lookup<T>(table: Record<GlucoseStatus, T>, status: GlucoseStatus | undefined): T {
  return (status && table[status]) ?? table[GlucoseStatus.Unknown];
}

export function getGlucoseStatusClass(status: GlucoseStatus | undefined): string {
  return lookup(glucoseStatusStyles, status);
}

/** A server status added or renamed without updating the ui table fails `check` here. */
const tileVariants: Record<GlucoseStatus, GlucoseTileVariant> = glucoseStatusTileVariant;

export function getGlucoseTileVariant(status: GlucoseStatus | undefined): GlucoseTileVariant {
  return lookup(tileVariants, status);
}

/**
 * The custom property holding a variant's colour. Undefined for the neutral fill, which each
 * surface draws its own way.
 */
export function getGlucoseVariantProperty(variant: GlucoseTileVariant): string | undefined {
  return variant === "neutral" ? undefined : `--glucose-${variant}`;
}

/** The colour a status fills its tile with, for a surface coloured inline. */
export function getGlucoseStatusColor(status: GlucoseStatus | undefined): string | undefined {
  const property = getGlucoseVariantProperty(getGlucoseTileVariant(status));
  return property && `var(${property})`;
}
