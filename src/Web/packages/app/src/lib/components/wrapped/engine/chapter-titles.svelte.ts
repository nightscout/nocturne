import { WrappedSlideKind } from "@nocturne/api-client";
import { CREW_CHAPTER, type ChapterId } from "./chapter-ids.js";

/** Built per call so wuchale reads them in the current locale. */
export function chapterTitles(): Record<ChapterId, string> {
  return {
    Cover: "Your year",
    Numbers: "The year in numbers",
    Moments: "Your best moments",
    Rhythm: "Your rhythm",
    Meals: "Meals",
    Odd: "Oddly specific",
    Nights: "Nights",
    Growth: "Growth",
    Back: "Coming back",
    Crew: "Your crew",
    Coda: "Sunrise",
  };
}

/**
 * The chapter's title in the story of `slides`. Many people use Nocturne alone, and then the API
 * sends no crew slide: the Crew chapter holds only their setup and is named for it.
 */
export function chapterTitle(id: ChapterId, slides: readonly { kind?: string | null }[]): string {
  if (id === CREW_CHAPTER && !slides.some((slide) => slide.kind === WrappedSlideKind.Crew))
    return "Your setup";
  return chapterTitles()[id];
}
