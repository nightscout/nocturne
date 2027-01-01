import { tick } from "svelte";

/** Sends a drag event to `target`. Returns false when the page took it. */
export const sendDrag = (target: Element, type: string): boolean =>
  target.dispatchEvent(
    new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: new DataTransfer() })
  );

/** Takes hold of `source`. What the page moves to make room is in its place afterwards. */
export async function startDrag(source: Element): Promise<void> {
  sendDrag(source, "dragstart");
  await tick();
}

/** Holds what is dragged over `target`. */
export async function dragOver(target: Element): Promise<void> {
  sendDrag(target, "dragover");
  await tick();
}
