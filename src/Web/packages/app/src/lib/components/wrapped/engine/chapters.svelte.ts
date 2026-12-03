import { WrappedSlideKind } from "@nocturne/api-client";
import type { PaletteId } from "water-ui";
import { isOneOf } from "#lib/utils/type-guards.js";
import { CREW_CHAPTER } from "./chapter-ids.js";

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

export interface ChapterSky {
  top: string;
  mid: string;
  low: string;
  glow: string;
  /** 0 is full night and 1 is daylight: the stars fade as it rises. */
  light: number;
}

export interface ChapterLook {
  /** The hour of the night the chapter stands for, on the 24-hour clock. */
  clock: string;
  /** The water-ui palette of the horizon wash. */
  palette: PaletteId;
  accent: string;
  sky: ChapterSky;
  /** Whether a chapter card opens the chapter. The cover and the coda are their own openings. */
  card: boolean;
}

export const CHAPTERS: Record<ChapterId, ChapterLook> = {
  Cover: {
    clock: "21:00",
    palette: "dusk",
    accent: "#ffb86a",
    sky: { top: "#0e1534", mid: "#2a2466", low: "#6a3c80", glow: "#ff9e6b", light: 0.08 },
    card: false,
  },
  Numbers: {
    clock: "22:00",
    palette: "dusk",
    accent: "#8ec5ff",
    sky: { top: "#0c1330", mid: "#20205a", low: "#4a2f72", glow: "#c86a8a", light: 0.04 },
    card: true,
  },
  Moments: {
    clock: "23:00",
    palette: "moonlight",
    accent: "#c4b4ff",
    sky: { top: "#0a1130", mid: "#141c48", low: "#26306a", glow: "#5b6fd6", light: 0 },
    card: true,
  },
  Rhythm: {
    clock: "00:00",
    palette: "moonlight",
    accent: "#c4b4ff",
    sky: { top: "#080e24", mid: "#0e1738", low: "#1a2658", glow: "#3f56c0", light: 0 },
    card: true,
  },
  Meals: {
    clock: "01:00",
    palette: "moonlight",
    accent: "#ffd230",
    sky: { top: "#070c20", mid: "#0c1433", low: "#18224e", glow: "#34479e", light: 0 },
    card: true,
  },
  Odd: {
    clock: "02:00",
    palette: "moonlight",
    accent: "#ff9ecf",
    sky: { top: "#060b1e", mid: "#0b1230", low: "#151f48", glow: "#2e3f92", light: 0 },
    card: true,
  },
  Nights: {
    clock: "03:00",
    palette: "slate",
    accent: "#8ec5ff",
    sky: { top: "#050918", mid: "#090f26", low: "#111a3a", glow: "#26336e", light: 0 },
    card: true,
  },
  Growth: {
    clock: "05:00",
    palette: "water",
    accent: "#5ee9b5",
    sky: { top: "#0b1430", mid: "#1c2c5c", low: "#3b5a96", glow: "#8fb3e8", light: 0.25 },
    card: true,
  },
  Back: {
    clock: "06:00",
    palette: "water",
    accent: "#5ee9b5",
    sky: { top: "#13204a", mid: "#33508c", low: "#9a96bc", glow: "#ffc89a", light: 0.45 },
    card: true,
  },
  Crew: {
    clock: "06:30",
    palette: "ember",
    accent: "#ffd230",
    sky: { top: "#1c2a5c", mid: "#5868a2", low: "#e2a8a0", glow: "#ffd39a", light: 0.65 },
    card: true,
  },
  Coda: {
    clock: "07:00",
    palette: "ember",
    accent: "#ffd230",
    sky: { top: "#2f417e", mid: "#b98a96", low: "#ffcf8f", glow: "#fff1cf", light: 1 },
    card: false,
  },
};

export function isChapterId(value: unknown): value is ChapterId {
  return isOneOf(CHAPTER_IDS, value);
}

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
  if (id === CREW_CHAPTER && !slides.some((slide) => slide.kind === WrappedSlideKind.Crew)) return "Your setup";
  return chapterTitles()[id];
}
