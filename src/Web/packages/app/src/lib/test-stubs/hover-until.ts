import { userEvent, type Locator } from "vitest/browser";
import { vi } from "vitest";

/**
 * Moves the pointer to `position` on `target` until `read` passes, and gives what it read. On a
 * busy machine one move takes longer than the second that `vi.waitFor` allows by default.
 */
export function hoverUntil<T>(
  target: Locator,
  position: { x: number; y: number },
  read: () => T
): Promise<T> {
  return vi.waitFor(async () => {
    await userEvent.hover(target, { position });
    return read();
  }, 5000);
}
