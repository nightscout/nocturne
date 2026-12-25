import { getActiveAlerts } from "#lib/api/generated/alerts.generated.remote.js";
import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";

/** How often to re-read the active-alert surface while the tab is visible. */
const POLL_MS = 10_000;

/**
 * Keeps the shared `getActiveAlerts` query fresh.
 *
 * Call this exactly once, from the component that mounts the alert surfaces. Every component that
 * reads `getActiveAlerts().current` sees the refreshed data, so a second caller would just double
 * the request rate for the same result — which is what happened when two alert surfaces each ran
 * their own timer at different cadences.
 */
export function pollActiveAlerts(): void {
  refreshOnVisible(() => getActiveAlerts().refresh(), POLL_MS);
}

/**
 * Goes on with the reads of {@link pollActiveAlerts} in a hidden tab while `sounding`, so an alarm
 * that sounds there stops when it is answered elsewhere or ends.
 */
export function pollHiddenWhile(sounding: () => boolean): void {
  $effect(() => {
    if (!sounding()) return;
    const timer = setInterval(() => {
      if (document.hidden) void getActiveAlerts().refresh();
    }, POLL_MS);
    return () => clearInterval(timer);
  });
}
