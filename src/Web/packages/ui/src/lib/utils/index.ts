import { clsx, type ClassValue } from "clsx";
import { twMerge } from "tailwind-merge";

export function cn(...inputs: ClassValue[]) {
  return twMerge(clsx(inputs));
}

/**
 * Copy text to the clipboard. The Clipboard API is unavailable on insecure
 * origins and rejects when the document lacks focus or permission, so callers
 * get a boolean rather than a promise that can reject.
 */
export async function copyToClipboard(text: string): Promise<boolean> {
  if (typeof navigator === "undefined" || !navigator.clipboard) return false;
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

/**
 * Copy text that is not known yet, such as a link that a save has to make valid first. Call it in
 * the click itself, before any await: Safari, and Firefox once a slow promise outlives the gesture,
 * refuse a clipboard write that starts after the click. Where `ClipboardItem` is missing, it waits
 * for the text and writes it then. False, with nothing copied, when `text` rejects or the write is
 * refused.
 */
export async function copyDeferredToClipboard(text: Promise<string>): Promise<boolean> {
  if (typeof navigator === "undefined" || !navigator.clipboard) {
    await text.catch(() => undefined);
    return false;
  }
  if (typeof ClipboardItem !== "undefined" && typeof navigator.clipboard.write === "function") {
    const blob = text.then((value) => new Blob([value], { type: "text/plain" }));
    // A write refused before it reads the item leaves `blob` with no one to see it reject.
    blob.catch(() => undefined);
    try {
      await navigator.clipboard.write([new ClipboardItem({ "text/plain": blob })]);
      return true;
    } catch {
      return false;
    }
  }
  let value: string;
  try {
    value = await text;
  } catch {
    return false;
  }
  return copyToClipboard(value);
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type WithoutChild<T> = T extends { child?: any } ? Omit<T, "child"> : T;
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type WithoutChildren<T> = T extends { children?: any }
  ? Omit<T, "children">
  : T;
export type WithoutChildrenOrChild<T> = WithoutChildren<WithoutChild<T>>;
export type WithElementRef<T, U extends HTMLElement = HTMLElement> = T & {
  ref?: U | null;
};

export type Prettify<T> = {
  [K in keyof T]: T[K];
} & {};
