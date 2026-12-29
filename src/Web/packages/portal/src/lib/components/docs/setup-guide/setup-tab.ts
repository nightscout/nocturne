/** The browser tab that has the first-run setup of Nocturne. */
export const SETUP_TAB = "nocturne-setup";

/**
 * Brings the tab of the setup to the front, or opens it. A link with this target loads the page
 * again, and the setup then loses a half-typed sign-in or the key that it shows one time. A new tab
 * starts the setup from its first question.
 *
 * The tab must keep its opener, or the browser does not find it by its name. It is the person's own
 * site.
 *
 * False when the browser opens no tab, and the link must do it.
 */
export function openSetupTab(url: string): boolean {
  const tab = window.open("", SETUP_TAB);
  if (!tab) return false;
  if (isNew(tab)) tab.location.href = url;
  else tab.focus();
  return true;
}

function isNew(tab: Window): boolean {
  try {
    return tab.location.href === "about:blank";
  } catch {
    // Only a page of another site refuses this, so the setup is open.
    return false;
  }
}
