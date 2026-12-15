export const TITLE_FAVICON_STORAGE_KEY = "nocturne-title-favicon-settings";

/** Browser-only preference kept in localStorage; the API never sees it. */
export interface TitleFaviconSettings {
  /** Master switch for title/favicon updates */
  enabled: boolean;
  /** Show glucose value in browser title */
  showBgValue: boolean;
  /** Show direction arrow in browser title */
  showDirection: boolean;
  /** Show delta in browser title */
  showDelta: boolean;
  /** Custom text prefix before BG value (e.g., "Nocturne") */
  customPrefix: string;
  /** Enable dynamic favicon generation */
  faviconEnabled: boolean;
  /** Show BG value on dynamic favicon */
  faviconShowBg: boolean;
  /** Color-code favicon background based on glucose status */
  faviconColorCoded: boolean;
  /** Flash title/favicon during active alarms (uses AlarmVisualSettings) */
  flashOnAlarm: boolean;
}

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

export function loadTitleFaviconSettings(): TitleFaviconSettings {
  const defaults = defaultTitleFaviconSettings();
  if (typeof localStorage === "undefined") return defaults;
  try {
    const stored = localStorage.getItem(TITLE_FAVICON_STORAGE_KEY);
    if (stored) {
      return { ...defaults, ...JSON.parse(stored) };
    }
  } catch (e) {
    console.error("Failed to load title/favicon settings:", e);
  }
  return defaults;
}
