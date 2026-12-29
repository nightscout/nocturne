import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach } from "vitest";

/** Makes the page's main pointer a finger, as on a phone or tablet, until it is called with false. */
export async function emulateTouch(enabled: boolean) {
  await cdp().send("Emulation.setTouchEmulationEnabled", { enabled });
}

/** Runs the tests of the enclosing `describe` on a phone held upright, with a finger as the pointer. */
export function onPhone() {
  const original = [window.innerWidth, window.innerHeight] as const;
  beforeEach(async () => {
    await emulateTouch(true);
    await page.viewport(360, 800);
  });
  afterEach(async () => {
    await emulateTouch(false);
    await page.viewport(...original);
  });
}

/** Whether `button` is on a line below `name`. Throws when either leaves the screen. */
export function isBelow(button: Element, name: Element): boolean {
  const [b, n] = [button.getBoundingClientRect(), name.getBoundingClientRect()];
  for (const box of [b, n])
    if (box.left < 0 || box.right > window.innerWidth)
      throw new Error(`Off the screen: ${box.left} to ${box.right} of ${window.innerWidth}.`);
  return b.top >= n.bottom;
}
