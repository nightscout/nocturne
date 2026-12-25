import { DeviceCategory, SitePlacementKind } from "#lib/api/index.js";

/** The category of the registered devices a site of a kind can belong to, or undefined for none. */
export function deviceCategoryOf(kind: SitePlacementKind): DeviceCategory | undefined {
  switch (kind) {
    case SitePlacementKind.Sensor:
      return DeviceCategory.CGM;
    case SitePlacementKind.InfusionSite:
      return DeviceCategory.InsulinPump;
    case SitePlacementKind.Injection:
      return undefined;
  }
}
