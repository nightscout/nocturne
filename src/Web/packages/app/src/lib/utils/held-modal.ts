/**
 * Opens a dialog as a modal for as long as it is attached. A modal dialog sits in the browser's top
 * layer, above every z-index (the coach-mark tour draws at 9999), and makes the page behind it
 * inert. Escape must not close it; Chrome closes it anyway on a second Escape with no click
 * between, so it reopens. Pair it with `oncancel` calling `preventDefault`.
 *
 * Focus starts on the heading the dialog's `aria-labelledby` names, which needs `tabindex="-1"`,
 * and not on a button: an Enter or Space already in flight when the dialog opens then presses
 * nothing.
 *
 * An open sheet, dialog or menu turns pointer events off on the body, which the dialog would
 * inherit: its buttons would then take no press.
 */
export function heldModal(dialog: HTMLDialogElement) {
  dialog.style.pointerEvents = "auto";
  const keepOpen = () => {
    if (dialog.open) return;
    dialog.showModal();
    focusHeading(dialog);
  };
  keepOpen();
  dialog.addEventListener("close", keepOpen);
  return () => {
    dialog.removeEventListener("close", keepOpen);
    dialog.close();
  };
}

/** Focuses the heading that labels the dialog; see {@link heldModal}. */
export function focusHeading(dialog: HTMLDialogElement) {
  const id = dialog.getAttribute("aria-labelledby");
  if (id) dialog.querySelector<HTMLElement>(`#${CSS.escape(id)}`)?.focus();
}
