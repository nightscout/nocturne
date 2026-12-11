import type { Attachment } from "svelte/attachments";

const sections = new WeakMap<object, Element>();

/** Records the section that shows `entry`, for what reads a slide off the screen. */
export function slideSection(entry: object): Attachment<Element> {
  return (el) => {
    sections.set(entry, el);
    return () => {
      if (sections.get(entry) === el) sections.delete(entry);
    };
  };
}

/** The section on screen that shows `entry`, if it is shown. */
export const sectionOf = (entry: object): Element | null => sections.get(entry) ?? null;
