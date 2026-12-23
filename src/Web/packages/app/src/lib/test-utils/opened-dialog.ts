import { expect } from "vitest";
import { render } from "vitest-browser-svelte";

/**
 * Waits until the dialog on top has the focus, which it takes one frame after it opens.
 *
 * `fill` focuses its field and sends the text as a second step. A dialog that takes the focus in
 * between gets the text in its own first field, and the field of the test keeps what it had.
 */
export async function dialogFocused() {
  await expect
    .poll(
      () => {
        const open = document.querySelectorAll('[role="dialog"][data-state="open"]');
        return open.item(open.length - 1)?.contains(document.activeElement) ?? false;
      },
      { message: "an open dialog has the focus", timeout: 10_000 }
    )
    .toBe(true);
}

/** Renders a component that opens a dialog at once, and waits for {@link dialogFocused}. */
export const renderDialog: typeof render = async (...args) => {
  const view = await render(...args);
  await dialogFocused();
  return view;
};
