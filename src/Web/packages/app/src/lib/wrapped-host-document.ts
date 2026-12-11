/**
 * Whether a document was served on the wrapped host, for browser code. It imports nothing, so the
 * preference store and the client hooks, which every page loads, take in nothing of the wrapped
 * host's routing (`#lib/wrapped-host.js`).
 */

/** The attribute the server puts on `<html>` of every page it serves on the wrapped host. */
export const WRAPPED_HOST_ATTRIBUTE = "data-wrapped-host";

/**
 * Whether this document was served on the wrapped host, which sets no cookie and sends the app no
 * report. Read from the markup, so code that runs as a module loads, before any layout data, knows
 * it. False outside a browser.
 */
export function isWrappedHostDocument(): boolean {
  return (
    typeof document !== "undefined" && document.documentElement.hasAttribute(WRAPPED_HOST_ATTRIBUTE)
  );
}
