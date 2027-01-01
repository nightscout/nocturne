/**
 * The films the docs can embed, by composition name (a report, `agp`, or a feature film,
 * `feature-bots`), and what `published/manifest.json` says of each: its words, as they were when it
 * was rendered.
 */
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { chaptersOf, sampleTimes, schedule } from "../src/tour/timing.js";
import { kindOf } from "./kind.js";

export const published = fileURLToPath(new URL("../published/", import.meta.url));
export const manifestPath = `${published}manifest.json`;

const kinds = [kindOf([]), kindOf(["--features"])];

/** Each film that has a script, by composition name, with what loads the script. */
export const films = Object.fromEntries(
  kinds.flatMap((kind) =>
    Object.keys(kind.list)
      .filter(kind.hasFilm)
      .map((name) => [kind.composition(name), () => kind.loadFilm(name)])
  )
);

/** The films that `ids` names, once each; throws on a name that is no film. */
export function chosen(ids) {
  const unknown = ids.filter((id) => !Object.hasOwn(films, id));
  if (unknown.length)
    throw new Error(`Not a film: ${unknown.join(", ")}. Films: ${Object.keys(films).join(", ")}`);
  return [...new Set(ids)];
}

export const readManifest = () =>
  existsSync(manifestPath) ? JSON.parse(readFileSync(manifestPath, "utf8")) : {};

/** Every word a film shows that its script holds, as the manifest keeps it. */
export const wordsOf = (film) => ({
  title: film.intro.title,
  summary: film.intro.line,
  transcript: film.scenes.map((scene) => ({
    heading: scene.heading,
    notes: scene.beats.map((beat) => beat.note),
  })),
});

/**
 * What the page of a film says that the film does not show, its chapters, and the moment its thumbnail is taken at,
 * in seconds.
 */
export const watchOf = (film) => ({
  watch: { title: film.watch.title, description: film.watch.description },
  thumbnailAt: sampleTimes(film)[film.watch.thumbnail.scene][film.watch.thumbnail.beat],
  chapters: chaptersOf(film),
});

/**
 * `film` with the notes it was published with, which set its times, or undefined when it has other scenes, beats or
 * actions now: its script then no longer says when its scenes start.
 */
export function asPublished(film, { transcript, duration }) {
  const shape = (scenes, notes) => scenes.map((scene) => notes(scene).length).join();
  if (shape(film.scenes, (scene) => scene.beats) !== shape(transcript, (scene) => scene.notes))
    return undefined;
  const then = {
    ...film,
    scenes: film.scenes.map((scene, i) => ({
      ...scene,
      beats: scene.beats.map((beat, j) => ({ ...beat, note: transcript[i].notes[j] })),
    })),
  };
  return schedule(then).total === duration ? then : undefined;
}

/** The published films whose script has other words now (`old`), and those with no script (`gone`). */
export async function withOldNotes(manifest, scripts = films) {
  const old = [];
  const gone = [];
  for (const [id, { title, summary, transcript }] of Object.entries(manifest)) {
    if (!Object.hasOwn(scripts, id)) gone.push(id);
    else if (
      JSON.stringify(wordsOf(await scripts[id]())) !==
      JSON.stringify({ title, summary, transcript })
    )
      old.push(id);
  }
  return { old, gone };
}
