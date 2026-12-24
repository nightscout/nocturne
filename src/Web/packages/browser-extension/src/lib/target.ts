/** The browser a build is for, set by `vite build --mode <target>` (vite.config.ts). */
export type Target = "chrome" | "firefox";

export const TARGET: Target = __TARGET__;

/** The browser's name, as the person knows it. */
export const BROWSER_NAME = TARGET === "firefox" ? "Firefox" : "Chrome";

/**
 * What the browser's notifications can do. Firefox shows no buttons (its schema marks them
 * unsupported) and has no `requireInteraction`, so a notification there opens the site when clicked
 * and alerts are acknowledged from the popup.
 */
export interface NotificationFeatures {
  buttons: boolean;
  /** An alert stays on screen until the person acts on it. */
  stayOnScreen: boolean;
}

export const NOTIFICATION_FEATURES: NotificationFeatures =
  TARGET === "firefox"
    ? { buttons: false, stayOnScreen: false }
    : { buttons: true, stayOnScreen: true };
