/**
 * Opens a dialog as a modal for as long as it is attached. A modal dialog sits
 * in the browser's top layer, above every z-index (the coach-mark tour draws at
 * 9999), and makes the page behind it inert. Escape must not close it; Chrome
 * closes it anyway on a second Escape with no click between, so it reopens.
 * Pair it with `oncancel` calling `preventDefault`.
 */
export function heldModal(dialog: HTMLDialogElement) {
  const keepOpen = () => {
    if (!dialog.open) dialog.showModal();
  };
  keepOpen();
  dialog.addEventListener("close", keepOpen);
  return () => {
    dialog.removeEventListener("close", keepOpen);
    dialog.close();
  };
}
