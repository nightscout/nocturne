/**
 * Sent by a page to the service worker when it has changed something the worker shows (a new
 * link, an acted-on notification), so it catches up now rather than at its next alarm.
 */
export const REFRESH_MESSAGE = "nocturne:refresh";

export function askWorkerToRefresh(): void {
  chrome.runtime.sendMessage(REFRESH_MESSAGE).catch(() => {
    // No worker listening yet: it catches up when it starts.
  });
}
