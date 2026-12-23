import { vi } from "vitest";
import { userEvent } from "vitest/browser";

/**
 * Moves the pointer to a corner of the body that `el` does not cover. `userEvent.unhover` ignores
 * its element and goes to the middle of the body, which a control can cover.
 */
async function movePointerOff(el: Element): Promise<void> {
  const body = document.body.getBoundingClientRect();
  const control = el.getBoundingClientRect();
  const corner = [
    { x: 1, y: 1 },
    { x: body.width - 1, y: 1 },
    { x: 1, y: body.height - 1 },
    { x: body.width - 1, y: body.height - 1 },
  ].find(({ x, y }) => {
    const left = body.left + x;
    const top = body.top + y;
    return left < control.left || left > control.right || top < control.top || top > control.bottom;
  });
  if (!corner) throw new Error("The control covers every corner of the body.");
  await userEvent.hover(document.body, { position: corner });
}

/**
 * The computed style of a control at rest: with the pointer an earlier test left on it moved away,
 * and with none of its transitions still running, since a colour read before then is one between
 * the two states.
 */
export async function restingStyle(el: Element): Promise<CSSStyleDeclaration> {
  await movePointerOff(el);
  await vi.waitFor(
    () => {
      if (el.matches(":hover")) throw new Error("The pointer is still on the control.");
      if (el.getAnimations().some((animation) => animation instanceof CSSTransition))
        throw new Error("A transition of the control is still running.");
    },
    { timeout: 3000 }
  );
  return getComputedStyle(el);
}
