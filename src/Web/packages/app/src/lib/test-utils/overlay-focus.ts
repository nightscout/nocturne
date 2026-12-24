import { expect } from "vitest";
import { render } from "vitest-browser-svelte";

/**
 * Waits until the dialog or menu on top has the focus, which it takes one frame after it opens, and
 * ends its opening animation.
 *
 * `fill` focuses its field and sends the text as a second step. A dialog that takes the focus in
 * between gets the text in its own first field, and the field of the test keeps what it had. A menu
 * takes the focus back from the item an arrow key moved to.
 *
 * A click presses and releases at one point. An overlay that moves in between is released on another
 * element, and its button gets no click.
 *
 * Before a dialog opens again, wait until it has gone: it closes with the focus still in it, which
 * passes here at once.
 */
export async function overlayFocused() {
  await expect
    .poll(() => topOverlay()?.contains(document.activeElement) ?? false, {
      message: "the open dialog or menu has the focus",
      timeout: 10_000,
    })
    .toBe(true);
  for (const animation of topOverlay()?.getAnimations() ?? []) animation.finish();
}

function topOverlay() {
  return [
    ...document.querySelectorAll(
      ':is([role="dialog"], [role="alertdialog"], [role="menu"])[data-state="open"]'
    ),
  ].at(-1);
}

/** Renders a component that opens a dialog at once, and waits for {@link overlayFocused}. */
export const renderDialog: typeof render = async (...args) => {
  const view = await render(...args);
  await overlayFocused();
  return view;
};
