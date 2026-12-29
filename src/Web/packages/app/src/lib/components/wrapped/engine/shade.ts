// The night a page keeps behind its words: how far down it reaches and how dark it is.
import type { Attachment } from "svelte/attachments";
import { isDawn } from "./chapters.js";
import type { ChapterId } from "./chapter-ids.js";

/** The strongest shade, for words that lie on the painted horizon. */
export const DARKEST = 0.52;

/**
 * How dark the shade behind the words is, 0 to 1, for words that end at `end` of the screen's
 * height. A dawn sky grows light from its middle down; at night only the horizon is light. The
 * coda's pages have a panel under their words.
 */
export function shadeFor(chapter: ChapterId, end: number): number {
  if (chapter === "Coda") return 0;
  const needed = isDawn(chapter) ? 0.15 + (end - 0.6) * 1.25 : ((end - 0.76) / 0.12) * DARKEST;
  return Math.min(DARKEST, Math.max(isDawn(chapter) ? 0.1 : 0, needed));
}

/** Where the lowest word of `page` ends, as a share of the screen's height. */
export function wordsEnd(page: Element): number {
  let bottom = 0;
  const range = document.createRange();
  const words = document.createTreeWalker(page, NodeFilter.SHOW_TEXT);
  for (let node = words.nextNode(); node; node = words.nextNode()) {
    if (!node.textContent?.trim() || node.parentElement?.closest(".sr-only")) continue;
    range.selectNodeContents(node);
    bottom = Math.max(bottom, range.getBoundingClientRect().bottom);
  }
  return Math.min(1, bottom / innerHeight);
}

/** Tells `found` where the page's words end, again when the fonts arrive or the screen changes. */
export function followWords(found: (end: number) => void): Attachment<Element> {
  return (page) => {
    let gone = false;
    const measure = () => {
      if (!gone) found(wordsEnd(page));
    };
    measure();
    void document.fonts.ready.then(measure);
    addEventListener("resize", measure);
    return () => {
      gone = true;
      removeEventListener("resize", measure);
    };
  };
}
