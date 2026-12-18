// Chapter ids and the other ids the code tests, in a plain module: in a .svelte.ts the translation
// catalog takes such literals for copy, and a translated id would never match.
import { isOneOf } from "#lib/utils/type-guards.js";

/** The API's `WrappedChapter` names, in story order. */
export const CHAPTER_IDS = [
  "Cover",
  "Numbers",
  "Moments",
  "Rhythm",
  "Meals",
  "Odd",
  "Nights",
  "Growth",
  "Back",
  "Crew",
  "Coda",
] as const;

export type ChapterId = (typeof CHAPTER_IDS)[number];

export function isChapterId(value: unknown): value is ChapterId {
  return isOneOf(CHAPTER_IDS, value);
}

/** The chapter the story opens on, and the one the notice screens sit under. */
export const COVER_CHAPTER = "Cover";

/** The chapter of the people who followed along, and of the setup. */
export const CREW_CHAPTER = "Crew";
