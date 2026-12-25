import type {
  DeviceEventType,
  SiteKindSettings,
  SitePlacementKind,
  TrackerCategory,
} from "#lib/api/index.js";
import { getSiteRotationSettings } from "#lib/api/generated/siteRotations.generated.remote.js";

/**
 * The kinds of site that the forms of this tenant ask for, each with the device events and trackers
 * it comes with. Empty while they load, and for a viewer who cannot read devices: a form without the
 * picker still saves.
 */
export class EnabledSiteKinds {
  readonly #settings = getSiteRotationSettings();
  readonly #enabled = $derived<SiteKindSettings[]>(
    this.#settings.error ? [] : (this.#settings.current?.kinds ?? []).filter((k) => k.enabled)
  );

  has(kind: SitePlacementKind): boolean {
    return this.#enabled.some((k) => k.kind === kind);
  }

  ofDeviceEvent(type: DeviceEventType | undefined): SitePlacementKind | undefined {
    return type && this.#enabled.find((k) => k.eventTypes?.includes(type))?.kind;
  }

  ofTracker(category: TrackerCategory | undefined): SitePlacementKind | undefined {
    return category && this.#enabled.find((k) => k.trackerCategories?.includes(category))?.kind;
  }
}
