/**
 * Hides or shows the tab without telling anyone, as the browser does before it
 * fires `visibilitychange`.
 */
export function setTabHidden(hidden: boolean) {
  Object.defineProperty(document, "hidden", {
    configurable: true,
    get: () => hidden,
  });
}

/** Hides or shows the tab and fires `visibilitychange`. */
export function changeTabVisibility(hidden: boolean) {
  setTabHidden(hidden);
  document.dispatchEvent(new Event("visibilitychange"));
}
