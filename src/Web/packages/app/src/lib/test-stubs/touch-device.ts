import { cdp } from "vitest/browser";

/** Makes the page's main pointer a finger, as on a phone or tablet, until it is called with false. */
export async function emulateTouch(enabled: boolean) {
  await cdp().send("Emulation.setTouchEmulationEnabled", { enabled });
}

/**
 * Whether `button` is on a line below `name`, on a phone held upright with a finger as its pointer.
 * Fails when either leaves the screen. Pair it with `emulateTouch(false)` in `afterEach`.
 */
export function isBelow(button: Element, name: Element): boolean {
  const [b, n] = [button.getBoundingClientRect(), name.getBoundingClientRect()];
  for (const box of [b, n])
    if (box.left < 0 || box.right > window.innerWidth)
      throw new Error(`Off the screen: ${box.left} to ${box.right} of ${window.innerWidth}.`);
  return b.top >= n.bottom;
}
