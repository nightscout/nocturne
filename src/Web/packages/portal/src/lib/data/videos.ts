/**
 * The docs videos, as `packages/video` published them. Each one has a page of its own,
 * `/docs/videos/<id>`.
 */
import manifest from "@nocturne/video/manifest.json";

export type Chapter = {
  /** What happens in this part, for a reader who has not seen the video. */
  name: string;
  /** Whole seconds from the start of the video. */
  start: number;
  end: number;
};

export type Video = {
  /** What its title card says, and the line below that. */
  title: string;
  summary: string;
  /** The title and the description of its own page. */
  watch: { title: string; description: string };
  duration: number;
  width: number;
  height: number;
  video: string;
  /** A frame of the video, taken at `thumbnailAt` seconds. */
  poster: string;
  thumbnailAt: number;
  uploadDate: string;
  chapters: Chapter[];
  transcript: { heading: string; notes: string[] }[];
};

export const VIDEOS: Record<string, Video> = manifest;

/** Where the build puts a file of a video (`scripts/sync-videos.mjs`), below the site's base path. */
export const videoFile = (file: string) => `/videos/${file}`;

export const watchPath = (id: string) => `/docs/videos/${id}`;

/** The query that opens the page of a video at a moment. */
export const momentQuery = (seconds: number): `?t=${number}` => `?t=${seconds}`;

/** The moment that the query of an address names, or undefined when it names none in the video. */
export function momentIn(search: string, duration: number): number | undefined {
  const given = new URLSearchParams(search).get("t");
  const seconds = given ? Number(given) : Number.NaN;
  return seconds >= 0 && seconds < duration ? seconds : undefined;
}

/** A time in a video as a player shows it: 65.9 is `1:05`. */
export function clockTime(seconds: number): string {
  const whole = Math.floor(seconds);
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, "0")}`;
}
