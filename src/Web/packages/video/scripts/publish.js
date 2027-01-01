/**
 * Turns rendered films into what the docs embed: `node scripts/publish.js [id...]` writes
 * published/<id>.mp4 (re-encoded for the web, playable before it has fully downloaded),
 * published/<id>.webp (its thumbnail, a frame of the film) and published/manifest.json. An id is a
 * composition name: a report (`agp`) or a feature film (`feature-bots`). Needs ffmpeg on PATH and a
 * current render in renders/<id>.mp4; with no ids it publishes every film that has a script.
 *
 * `--watch` needs no render: it writes again only what a film's `watch` and the `chapter` of its
 * scenes say, and takes the thumbnail from the published film. With no ids it does so for every
 * published film.
 *
 * The published files are committed, as the docs screenshots are, so the portal build needs neither
 * a render nor ffmpeg.
 */
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { schedule } from "../src/tour/timing.js";
import {
  asPublished,
  chosen,
  films,
  manifestPath,
  published as out,
  readManifest,
  watchOf,
  wordsOf,
} from "./published.js";

const watchOnly = process.argv.includes("--watch");
const ids = process.argv.slice(2).filter((arg) => arg !== "--watch");
mkdirSync(out, { recursive: true });
const manifest = readManifest();
const names = ids.length ? chosen(ids) : Object.keys(watchOnly ? manifest : films);

function ffmpeg(args) {
  const { status, stderr } = spawnSync("ffmpeg", ["-v", "error", "-y", ...args], {
    encoding: "utf8",
  });
  if (status !== 0) throw new Error(`ffmpeg ${args.join(" ")}\n${stderr}`);
}

/** Takes the thumbnail of `name` from the film at `source`. */
function takeThumbnail(name, source, { thumbnailAt }) {
  ffmpeg([
    "-ss",
    String(thumbnailAt),
    "-i",
    source,
    "-frames:v",
    "1",
    "-vf",
    "scale=1280:-1",
    "-quality",
    "80",
    `${out}${name}.webp`,
  ]);
}

/**
 * Every film is looked at before anything is written, so that a film that cannot be done leaves the
 * others whole.
 */
async function republishWatch() {
  const pages = [];
  const renderAgain = [];
  for (const name of names) {
    const film =
      Object.hasOwn(manifest, name) &&
      films[name] &&
      asPublished(await films[name](), manifest[name]);
    if (film) pages.push([name, watchOf(film)]);
    else renderAgain.push(name);
  }
  if (renderAgain.length) {
    const why = `Not published, or its scenes changed since. Render again: ${renderAgain.join(" ")}.`;
    if (ids.length) throw new Error(why);
    console.log(why);
  }
  for (const [name, watch] of pages) {
    takeThumbnail(name, `${out}${name}.mp4`, watch);
    const { transcript, ...entry } = manifest[name];
    manifest[name] = { ...entry, ...watch, transcript };
    console.log(`published the page of ${name}`);
  }
}

if (watchOnly) await republishWatch();
for (const name of watchOnly ? [] : names) {
  const render = fileURLToPath(new URL(`../renders/${name}.mp4`, import.meta.url));
  if (!existsSync(render))
    throw new Error(
      `No render of ${name}: build it, then run \`node scripts/hyperframes.js render ${name}\`.`
    );
  const film = await films[name]();

  // Report UI is mostly still between moves, so a high CRF stays sharp at a fraction of the size.
  ffmpeg([
    "-i",
    render,
    "-c:v",
    "libx264",
    "-preset",
    "slow",
    "-crf",
    "28",
    "-pix_fmt",
    "yuv420p",
    "-movflags",
    "+faststart",
    "-an",
    `${out}${name}.mp4`,
  ]);
  const watch = watchOf(film);
  takeThumbnail(name, `${out}${name}.mp4`, watch);

  const { title, summary, transcript } = wordsOf(film);
  manifest[name] = {
    title,
    summary,
    duration: schedule(film).total,
    width: 1920,
    height: 1080,
    video: `${name}.mp4`,
    poster: `${name}.webp`,
    // The day it was first published, which a new render of it does not change.
    uploadDate: manifest[name]?.uploadDate ?? new Date().toISOString(),
    ...watch,
    transcript,
  };
  console.log(`published ${name}`);
}

const sorted = Object.fromEntries(
  Object.keys(manifest)
    .sort()
    .map((key) => [key, manifest[key]])
);
writeFileSync(manifestPath, JSON.stringify(sorted, null, 2) + "\n");
