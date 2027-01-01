import { cdp } from "vitest/browser";

/**
 * Sets the font size a person chooses in the browser, 16 px unless they do. Media queries follow
 * it, and not the font size of the page. It outlives a test, so set 16 again after.
 */
export const setDefaultFont = (standard: number) =>
  cdp().send("Page.setFontSizes", { fontSizes: { standard } });
