import { expect } from "vitest";
import { render } from "vitest-browser-svelte";

/**
 * Waits until the dialog or menu on top has the focus, which it takes one frame after it opens.
 *
 * `fill` focuses its field and sends the text as a second step. A dialog that takes the focus in
 * between gets the text in its own first field, and the field of the test keeps what it had. A menu
 * takes the focus back from the item an arrow key moved to.
 *
 * Before a dialog opens again, wait until it has gone: it closes with the focus still in it, which
 * passes here at once.
 */
export async function overlayFocused() {
  await expect
    .poll(
      () => {
        const open = document.querySelectorAll(
          ':is([role="dialog"], [role="alertdialog"], [role="menu"])[data-state="open"]'
        );
        return open.item(open.length - 1)?.contains(document.activeElement) ?? false;
      },
      { message: "the open dialog or menu has the focus", timeout: 10_000 }
    )
    .toBe(true);
}

/** Renders a component that opens a dialog at once, and waits for {@link overlayFocused}. */
export const renderDialog: typeof render = async (...args) => {
  const view = await render(...args);
  await overlayFocused();
  return view;
};
