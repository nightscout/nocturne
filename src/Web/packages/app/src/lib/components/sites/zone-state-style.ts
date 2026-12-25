import { SiteZoneState } from "#lib/api/index.js";

/**
 * How each state looks on the map and in its key. The resting zones also have stripes, and an empty
 * shape is one that was not used, so the states differ without their colors.
 */
export const ZONE_STATE_FILL: Record<SiteZoneState, string> = {
  [SiteZoneState.InUse]: "fill-status-info stroke-status-info",
  [SiteZoneState.Resting]: "fill-severity-hazard stroke-severity-hazard",
  [SiteZoneState.Rested]: "fill-status-normal stroke-status-normal",
  [SiteZoneState.NotUsed]: "fill-background stroke-muted-foreground",
};

export const ZONE_STATES: readonly SiteZoneState[] = [
  SiteZoneState.InUse,
  SiteZoneState.Resting,
  SiteZoneState.Rested,
  SiteZoneState.NotUsed,
];
