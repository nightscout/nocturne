import {
  RANGE_PALETTE_CLASS,
  THEME_ROOT_CLASS,
} from "@nocturne/app/stores/appearance-store.svelte";
import { writeTileColours, type Display, type TileColours } from "./settings";

/**
 * Puts the person's colour theme, range palette and the system's dark mode on the page, as the app
 * does.
 */
export function applyTheme(display: Display): void {
  const root = document.documentElement;
  for (const [name, className] of Object.entries(THEME_ROOT_CLASS)) {
    if (className) root.classList.toggle(className, name === display.colorTheme);
  }
  root.classList.toggle(RANGE_PALETTE_CLASS, display.rangePalette === "clarity");
  root.classList.toggle("dark", matchMedia("(prefers-color-scheme: dark)").matches);
}

/**
 * Reads the tile colours of the theme on this page (the classes `applyTheme` set) and stores them
 * for the service worker's toolbar icon. A neutral tile is the muted surface, as
 * `GlucoseValueIndicator` draws it.
 */
export async function storeTileColours(): Promise<void> {
  const style = getComputedStyle(document.documentElement);
  const tile = (token: string) => ({
    fill: style.getPropertyValue(token).trim(),
    ink: style.getPropertyValue(`${token}-foreground`).trim(),
  });
  const colours: TileColours = {
    "very-low": tile("--glucose-very-low"),
    low: tile("--glucose-low"),
    "in-range": tile("--glucose-in-range"),
    high: tile("--glucose-high"),
    "very-high": tile("--glucose-very-high"),
    neutral: tile("--muted"),
  };
  if (Object.values(colours).every((c) => c.fill && c.ink)) await writeTileColours(colours);
}
