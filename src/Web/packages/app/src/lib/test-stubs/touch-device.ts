import { cdp } from "vitest/browser";

/** Makes the page's main pointer a finger, as on a phone or tablet, until it is called with false. */
export async function emulateTouch(enabled: boolean) {
  await cdp().send("Emulation.setTouchEmulationEnabled", { enabled });
}
