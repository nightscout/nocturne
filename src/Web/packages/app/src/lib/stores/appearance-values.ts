// The appearance values with no store behind them, for code that cannot load the store (it reads
// browser storage when it loads), such as the Chrome extension's service worker.

export const COLOR_THEMES = ["nocturne", "trio", "aaps", "classic", "nightscout"] as const;

/** Color theme - visual styling */
export type ColorTheme = (typeof COLOR_THEMES)[number];

export const GLUCOSE_RANGE_PALETTES = ["theme", "clarity"] as const;

/** Glucose range palette: the theme's own range colours, or distinct colours for every band */
export type GlucoseRangePalette = (typeof GLUCOSE_RANGE_PALETTES)[number];

export function isColorTheme(value: unknown): value is ColorTheme {
  return COLOR_THEMES.some((theme) => theme === value);
}

export function isGlucoseRangePalette(value: unknown): value is GlucoseRangePalette {
  return GLUCOSE_RANGE_PALETTES.some((palette) => palette === value);
}
