import {
  PREFS_COOKIE_NAME,
  RANGE_PALETTE_CLASS,
  THEME_ROOT_CLASS,
  colorTheme,
  glucoseRangePalette,
  parseColorSchemeCookie,
} from "#lib/stores/appearance-store.svelte.js";
import {
  displayPreferenceLayers,
  displayPreferenceSources,
} from "#lib/server/display-preference-layers.js";

const DARK_HTML_CLASS = '<html lang="en" class="dark">';

/**
 * App.html ships dark. Only a stored light scheme changes that: the server cannot know the system
 * preference, so `system` keeps the dark default and mode-watcher's inline script corrects it. A
 * light page carries no class, which the watercolour stills' CSS reads as "follow the system", so
 * it also names the surface (`data-nwc-surface`) for a reader whose scripts do not run; app.html's
 * inline script writes it for everyone else, after mode-watcher's. The named colour theme and the
 * distinct range palette come from the layers the browser resolves them through, including the
 * owner's presentation the root layout's load leaves on `locals` for a share or guest viewer.
 */
export function renderRootClasses(
  html: string,
  cookies: { get(name: string): string | undefined },
  locals: App.Locals
): string {
  const classes: string[] = [];
  const light = parseColorSchemeCookie(cookies.get(PREFS_COOKIE_NAME)) === "light";
  if (!light) classes.push("dark");
  const layers = displayPreferenceLayers(
    displayPreferenceSources(locals, cookies, locals.tenantPresentation ?? null)
  );
  const className = THEME_ROOT_CLASS[colorTheme.resolve(layers)];
  if (className) classes.push(className);
  if (glucoseRangePalette.resolve(layers) === "clarity") classes.push(RANGE_PALETTE_CLASS);
  const attribute = classes.length ? ` class="${classes.join(" ")}"` : "";
  const surface = light ? ' data-nwc-surface="light"' : "";
  return html.replace(DARK_HTML_CLASS, `<html lang="en"${attribute}${surface}>`);
}
