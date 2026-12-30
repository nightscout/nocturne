import {
  BodySite,
  DeviceEventType,
  SitePlacementKind,
  SiteZoneState,
  TrackerCategory,
  type SiteRotationSettings,
  type SiteRotationState,
} from "#lib/api/index.js";

export const SITE_SETTINGS: SiteRotationSettings = {
  kinds: [
    {
      kind: SitePlacementKind.InfusionSite,
      enabled: true,
      restDays: 14,
      eventTypes: [DeviceEventType.SiteChange, DeviceEventType.PodChange],
      trackerCategories: [TrackerCategory.Cannula, TrackerCategory.Pod],
    },
    {
      kind: SitePlacementKind.Sensor,
      enabled: false,
      restDays: 14,
      eventTypes: [DeviceEventType.SensorChange],
      trackerCategories: [TrackerCategory.Sensor],
    },
    { kind: SitePlacementKind.Injection, enabled: true, restDays: 28 },
  ],
};

export const SITE_MAP: SiteRotationState = {
  kind: SitePlacementKind.InfusionSite,
  restDays: 14,
  zones: [
    { zone: BodySite.FrontLeftLowerAbdomen, isTypical: true, state: SiteZoneState.InUse },
    {
      zone: BodySite.FrontRightLowerAbdomen,
      isTypical: true,
      state: SiteZoneState.Resting,
      restingUntilMills: Date.UTC(2026, 11, 30, 12),
    },
    { zone: BodySite.BackLeftButtock, isTypical: true, state: SiteZoneState.Rested },
    { zone: BodySite.FrontLeftUpperChest, isTypical: false, state: SiteZoneState.NotUsed },
  ],
  suggestedZone: BodySite.BackLeftButtock,
  suggestedIsResting: false,
};
