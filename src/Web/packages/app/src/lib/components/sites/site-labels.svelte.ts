import { BodySite, SiteArrow, SitePlacementKind, SiteZoneState } from "#lib/api/index.js";
import type { SitePlacement } from "#lib/api/index.js";

/** Built per call so wuchale reads them in the current locale. */
function zoneLabels(): Record<BodySite, string> {
  return {
    [BodySite.FrontRightUpperChest]: "Right upper chest",
    [BodySite.FrontLeftUpperChest]: "Left upper chest",
    [BodySite.SideRightUpperArm]: "Right upper arm, side",
    [BodySite.SideLeftUpperArm]: "Left upper arm, side",
    [BodySite.BackRightUpperArm]: "Right upper arm, back",
    [BodySite.BackLeftUpperArm]: "Left upper arm, back",
    [BodySite.SideRightUpperAbdomen]: "Right upper abdomen, side",
    [BodySite.SideLeftUpperAbdomen]: "Left upper abdomen, side",
    [BodySite.SideRightLowerAbdomen]: "Right lower abdomen, side",
    [BodySite.SideLeftLowerAbdomen]: "Left lower abdomen, side",
    [BodySite.FrontRightUpperAbdomen]: "Right upper abdomen, front",
    [BodySite.FrontLeftUpperAbdomen]: "Left upper abdomen, front",
    [BodySite.FrontRightLowerAbdomen]: "Right lower abdomen, front",
    [BodySite.FrontLeftLowerAbdomen]: "Left lower abdomen, front",
    [BodySite.BackRightButtock]: "Right buttock",
    [BodySite.BackLeftButtock]: "Left buttock",
    [BodySite.BackRightLowerBack]: "Right lower back",
    [BodySite.BackLeftLowerBack]: "Left lower back",
    [BodySite.FrontRightUpperThigh]: "Right upper thigh, front",
    [BodySite.FrontLeftUpperThigh]: "Left upper thigh, front",
    [BodySite.FrontRightLowerThigh]: "Right lower thigh, front",
    [BodySite.FrontLeftLowerThigh]: "Left lower thigh, front",
    [BodySite.SideRightUpperThigh]: "Right upper thigh, side",
    [BodySite.SideLeftUpperThigh]: "Left upper thigh, side",
    [BodySite.SideRightLowerThigh]: "Right lower thigh, side",
    [BodySite.SideLeftLowerThigh]: "Left lower thigh, side",
    [BodySite.Other]: "Other place",
  };
}

export function zoneLabel(zone: BodySite): string {
  return zoneLabels()[zone];
}

/** The zone of a stored site, by the name an app gave it when the body map has no such zone. */
export function placementZoneLabel(
  placement: Pick<SitePlacement, "bodySite" | "rawBodySite">
): string {
  return placement.rawBodySite || zoneLabel(placement.bodySite ?? BodySite.Other);
}

function kindLabels(): Record<SitePlacementKind, string> {
  return {
    [SitePlacementKind.InfusionSite]: "Infusion set or pod",
    [SitePlacementKind.Sensor]: "Sensor",
    [SitePlacementKind.Injection]: "Injection",
  };
}

export function siteKindLabel(kind: SitePlacementKind): string {
  return kindLabels()[kind];
}

function stateLabels(): Record<SiteZoneState, string> {
  return {
    [SiteZoneState.InUse]: "In use",
    [SiteZoneState.Resting]: "Resting",
    [SiteZoneState.Rested]: "Rested",
    [SiteZoneState.NotUsed]: "Not used",
  };
}

export function zoneStateLabel(state: SiteZoneState): string {
  return stateLabels()[state];
}

function arrowLabels(): Record<SiteArrow, string> {
  return {
    [SiteArrow.Up]: "Up",
    [SiteArrow.UpRight]: "Up and right",
    [SiteArrow.Right]: "Right",
    [SiteArrow.DownRight]: "Down and right",
    [SiteArrow.Down]: "Down",
    [SiteArrow.DownLeft]: "Down and left",
    [SiteArrow.Left]: "Left",
    [SiteArrow.UpLeft]: "Up and left",
    [SiteArrow.Center]: "Center",
  };
}

export function arrowLabel(arrow: SiteArrow): string {
  return arrowLabels()[arrow];
}

/**
 * What an arrow can be. Which of the two the person meant is not recorded, so no text may choose
 * one.
 */
export function arrowMeaning(): string {
  return "An arrow shows a place within the zone, or the way that a pod points.";
}
