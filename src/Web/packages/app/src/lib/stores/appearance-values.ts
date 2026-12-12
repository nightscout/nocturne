// The appearance values with no store behind them, for code that cannot load the store (it reads
// browser storage when it loads), such as the Chrome extension's service worker.

import { ColorThemePreference, GlucoseRangePalettePreference } from "@nocturne/api-client";

/** Color theme - visual styling */
export type ColorTheme = `${ColorThemePreference}`;

/** Glucose range palette: the theme's own range colours, or distinct colours for every band */
export type GlucoseRangePalette = `${GlucoseRangePalettePreference}`;

export function isColorTheme(value: unknown): value is ColorTheme {
  return Object.values(ColorThemePreference).some((theme) => theme === value);
}

export function isGlucoseRangePalette(value: unknown): value is GlucoseRangePalette {
  return Object.values(GlucoseRangePalettePreference).some((palette) => palette === value);
}
