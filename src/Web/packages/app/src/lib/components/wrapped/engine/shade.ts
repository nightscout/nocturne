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

/** What `read` finds with the words of `page` where they come to rest, not where they rise from. */
function atRest<T>(page: Element, read: () => T): T {
  const moving = page
    .getAnimations({ subtree: true })
    .filter((a) => a instanceof CSSAnimation && a.playState !== "finished")
    .map((animation) => ({
      animation,
      now: animation.currentTime,
      end: animation.effect?.getComputedTiming().endTime,
    }))
    .filter(({ end }) => Number.isFinite(end));
  for (const { animation, end } of moving) animation.currentTime = end!;
  try {
    return read();
  } finally {
    for (const { animation, now } of moving) animation.currentTime = now;
  }
}

/** Where the lowest word of `page` ends, as a share of the screen's height. */
export function wordsEnd(page: Element): number {
  const range = document.createRange();
  const words = document.createTreeWalker(page, NodeFilter.SHOW_TEXT);
  return atRest(page, () => {
    let bottom = 0;
    for (let node = words.nextNode(); node; node = words.nextNode()) {
      if (!node.textContent?.trim() || node.parentElement?.closest(".sr-only")) continue;
      range.selectNodeContents(node);
      bottom = Math.max(bottom, range.getBoundingClientRect().bottom);
    }
    return Math.min(1, bottom / innerHeight);
  });
}

/**
 * Keeps in `ends` where the words of `entry`'s page end, again when the fonts arrive or the screen
 * changes. Each page has its own place there: one that comes back while it still fades is not
 * attached again.
 */
export function followWords(entry: object, ends: Map<object, number>): Attachment<Element> {
  return (page) => {
    let gone = false;
    const measure = () => {
      if (!gone) ends.set(entry, wordsEnd(page));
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
