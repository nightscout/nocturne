import { isGlucoseUnits, type GlucoseTileVariant, type GlucoseUnits } from "@nocturne/ui/glucose";
import {
  ColorThemePreference,
  GlucoseRangePalettePreference,
  type UserDisplayPreferences,
} from "@nocturne/api-client";
import type { ColorTheme, GlucoseRangePalette } from "@nocturne/app/stores/appearance-values.ts";
import { isStringEnumMember } from "@nocturne/app/utils/type-guards";
import { isRecord } from "./guards";

/**
 * What this browser shows. Kept in `chrome.storage.sync`, so it follows the person's browser
 * sign-in (Chrome profile, Firefox account).
 */
export interface Settings {
  /** Show an alert from Nocturne as a browser notification. */
  alertNotifications: boolean;
  /** Show every other in-app notification as a browser notification. */
  otherNotifications: boolean;
  /** Draw the current glucose as the toolbar icon. */
  toolbarGlucose: boolean;
}

export const DEFAULT_SETTINGS: Settings = {
  alertNotifications: true,
  otherNotifications: true,
  toolbarGlucose: true,
};

const SETTINGS_KEY = "settings";

/** A setting the stored value lacks, or holds as something other than a boolean, has its default. */
export function settingsFrom(value: unknown): Settings {
  const stored = isRecord(value) ? value : {};
  const flag = (key: keyof Settings) =>
    typeof stored[key] === "boolean" ? stored[key] : DEFAULT_SETTINGS[key];
  return {
    alertNotifications: flag("alertNotifications"),
    otherNotifications: flag("otherNotifications"),
    toolbarGlucose: flag("toolbarGlucose"),
  };
}

export async function readSettings(): Promise<Settings> {
  const stored = await chrome.storage.sync.get<{ [SETTINGS_KEY]?: unknown }>(SETTINGS_KEY);
  return settingsFrom(stored[SETTINGS_KEY]);
}

export async function writeSettings(patch: Partial<Settings>): Promise<Settings> {
  const next = { ...(await readSettings()), ...patch };
  await chrome.storage.sync.set({ [SETTINGS_KEY]: next });
  return next;
}

export function onSettingsChanged(listener: (settings: Settings) => void): () => void {
  const handler = (changes: Record<string, chrome.storage.StorageChange>, area: string) => {
    if (area === "sync" && SETTINGS_KEY in changes) {
      listener(settingsFrom(changes[SETTINGS_KEY].newValue));
    }
  };
  chrome.storage.onChanged.addListener(handler);
  return () => chrome.storage.onChanged.removeListener(handler);
}

/** The person's display preferences on the linked server, as the extension last read them. */
export interface Display {
  units: GlucoseUnits;
  /** Null is the default theme. */
  colorTheme: ColorTheme | null;
  /** Null is the theme's own. */
  rangePalette: GlucoseRangePalette | null;
}

const DISPLAY_KEY = "display";

export function displayFrom(preferences: UserDisplayPreferences | undefined): Display {
  return {
    units: isGlucoseUnits(preferences?.glucoseUnits) ? preferences.glucoseUnits : "mg/dl",
    colorTheme: isStringEnumMember(ColorThemePreference, preferences?.colorTheme)
      ? preferences.colorTheme
      : null,
    rangePalette: isStringEnumMember(
      GlucoseRangePalettePreference,
      preferences?.glucoseRangePalette
    )
      ? preferences.glucoseRangePalette
      : null,
  };
}

function isDisplay(value: unknown): value is Display {
  return (
    isRecord(value) &&
    isGlucoseUnits(value.units) &&
    (value.colorTheme === null || isStringEnumMember(ColorThemePreference, value.colorTheme)) &&
    (value.rangePalette === null ||
      isStringEnumMember(GlucoseRangePalettePreference, value.rangePalette))
  );
}

export async function readDisplay(): Promise<Display> {
  const stored = await chrome.storage.local.get<{ [DISPLAY_KEY]?: unknown }>(DISPLAY_KEY);
  const display = stored[DISPLAY_KEY];
  return isDisplay(display) ? display : displayFrom(undefined);
}

export async function writeDisplay(display: Display): Promise<void> {
  await chrome.storage.local.set({ [DISPLAY_KEY]: display });
}

/** A current-reading tile's fill and ink, as CSS colours. */
export type TileColours = Record<GlucoseTileVariant, { fill: string; ink: string }>;

const TILE_COLOURS_KEY = "tileColours";

const TILE_VARIANTS: GlucoseTileVariant[] = [
  "very-low",
  "low",
  "in-range",
  "high",
  "very-high",
  "neutral",
];

function isTileColours(value: unknown): value is TileColours {
  return (
    isRecord(value) &&
    TILE_VARIANTS.every((variant) => {
      const tile = value[variant];
      return isRecord(tile) && typeof tile.fill === "string" && typeof tile.ink === "string";
    })
  );
}

/**
 * The tile colours of the person's theme. The service worker has no stylesheet to resolve them
 * from, so the extension's pages, which load the theme, store them (`storeTileColours`).
 */
export async function readTileColours(): Promise<TileColours | null> {
  const stored = await chrome.storage.local.get<{ [TILE_COLOURS_KEY]?: unknown }>(TILE_COLOURS_KEY);
  const colours = stored[TILE_COLOURS_KEY];
  return isTileColours(colours) ? colours : null;
}

export async function writeTileColours(colours: TileColours): Promise<void> {
  await chrome.storage.local.set({ [TILE_COLOURS_KEY]: colours });
}
