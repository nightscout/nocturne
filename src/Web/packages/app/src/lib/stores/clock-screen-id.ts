import { randomUUID } from "#lib/utils/index.js";

const SCREEN_KEY = "nocturne:clock-screen";

let screen: string | null = null;

/**
 * A random id for this screen, sent with each clock heartbeat so the owner's list tells two screens
 * on one link apart. It grants nothing and names no one. It is kept for the tab's session, so a
 * reload is the same screen, and so is a duplicate of the tab, which copies it; a browser that
 * refuses storage gets a new one with each page load.
 */
export function clockScreenId(): string {
  if (screen !== null) return screen;
  try {
    screen = sessionStorage.getItem(SCREEN_KEY);
    if (screen === null) {
      screen = randomUUID();
      sessionStorage.setItem(SCREEN_KEY, screen);
    }
  } catch {
    screen ??= randomUUID();
  }
  return screen;
}
