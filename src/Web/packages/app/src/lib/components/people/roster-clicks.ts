import { expect } from "vitest";

/**
 * Waits until a click at the centre of `target` reaches `reaches`. A row is
 * `content-visibility: auto` (ROW_ITEM), so until the first rendering update
 * after it mounts its content is skipped and a click on it reaches the row
 * itself. A pointer cannot click a row before it is drawn; a forced click can.
 */
export async function untilAClickOn(target: Element, reaches: Element) {
  await expect
    .poll(() => {
      const box = target.getBoundingClientRect();
      const hit = document.elementFromPoint(
        box.left + box.width / 2,
        box.top + box.height / 2
      );
      return hit != null && reaches.contains(hit);
    })
    .toBe(true);
}
