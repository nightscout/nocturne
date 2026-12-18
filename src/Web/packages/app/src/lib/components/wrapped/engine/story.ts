import { CHAPTERS } from "./chapters.js";
import { COVER_CHAPTER, isChapterId, type ChapterId } from "./chapter-ids.js";

/** Seconds a chapter card stays; the API's composer counts the same. */
export const CHAPTER_CARD_SECONDS = 3.2;
/** Seconds for a slide whose `seconds` is missing. */
export const DEFAULT_SLIDE_SECONDS = 7;

/** What the player needs of an API slide. The generated client makes every field optional. */
export interface StorySlide {
  kind?: string | null;
  chapter?: string | null;
  seconds?: number | null;
}

/**
 * A chapter card the player inserts where the chapter changes. It is presentation, not an API
 * slide.
 */
export interface CardEntry {
  type: "card";
  chapter: ChapterId;
  seconds: number;
}

export interface SlideEntry<T> {
  type: "slide";
  chapter: ChapterId;
  seconds: number;
  slide: T;
}

/**
 * One step of the story. Each entry is a fresh object made once per story, so its identity is the
 * key a slide passes to `plot`.
 */
export type StoryEntry<T> = CardEntry | SlideEntry<T>;

/**
 * The story's steps: every slide, with a chapter card before the first slide of each carded
 * chapter. A slide with no known chapter stays in the chapter before it.
 */
export function storyEntries<T extends StorySlide>(slides: readonly T[]): StoryEntry<T>[] {
  const out: StoryEntry<T>[] = [];
  let previous: ChapterId | undefined;
  for (const slide of slides) {
    const chapter = isChapterId(slide.chapter) ? slide.chapter : (previous ?? "Numbers");
    if (chapter !== previous && CHAPTERS[chapter].card) {
      out.push({ type: "card", chapter, seconds: CHAPTER_CARD_SECONDS });
    }
    const seconds =
      slide.seconds != null && slide.seconds > 0 ? slide.seconds : DEFAULT_SLIDE_SECONDS;
    out.push({ type: "slide", chapter, seconds, slide });
    previous = chapter;
  }
  return out;
}

/**
 * The progress bar's segments: one per chapter run after the cover, each the indexes of its
 * entries.
 */
export function progressGroups(entries: readonly StoryEntry<unknown>[]): number[][] {
  const groups: number[][] = [];
  let previous: ChapterId | undefined;
  entries.forEach((entry, index) => {
    if (entry.chapter === COVER_CHAPTER) return;
    if (entry.chapter !== previous) groups.push([]);
    previous = entry.chapter;
    groups[groups.length - 1]!.push(index);
  });
  return groups;
}

/** How much of a segment is filled, 0 to 1, with the current entry `progress` of the way through. */
export function segmentFill(group: readonly number[], current: number, progress: number): number {
  const first = group[0];
  const last = group[group.length - 1];
  if (first === undefined || last === undefined) return 0;
  if (current > last) return 1;
  if (current < first) return 0;
  return (current - first + progress) / group.length;
}

/** The carded chapters the story runs through, in order: the cover's contents. */
export function storyChapters(entries: readonly StoryEntry<unknown>[]): ChapterId[] {
  const out: ChapterId[] = [];
  for (const entry of entries) {
    if (CHAPTERS[entry.chapter].card && !out.includes(entry.chapter)) out.push(entry.chapter);
  }
  return out;
}
