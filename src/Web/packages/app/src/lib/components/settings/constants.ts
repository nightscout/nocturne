import type { TitleFaviconSettings } from "#lib/stores/serverSettings.js";

export function defaultTitleFaviconSettings(): TitleFaviconSettings {
  return {
    enabled: true,
    showBgValue: true,
    showDirection: true,
    showDelta: false,
    customPrefix: "Nocturne",
    faviconEnabled: true,
    faviconShowBg: true,
    faviconColorCoded: true,
    flashOnAlarm: true,
  };
}
