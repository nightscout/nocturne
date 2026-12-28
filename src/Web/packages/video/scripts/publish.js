/**
 * Turns rendered films into what the docs embed: `node scripts/publish.js [id...]` writes
 * published/<id>.mp4 (re-encoded for the web, playable before it has fully downloaded),
 * published/<id>.webp (the title card, as the poster) and published/manifest.json. An id is a
 * composition name: a report (`agp`) or a feature film (`feature-bots`). Needs ffmpeg on PATH and a
 * current render in renders/<id>.mp4; with no ids it publishes every film that has a script.
 *
 * The published files are committed, as the docs screenshots are, so the portal build needs neither
 * a render nor ffmpeg.
 */
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { INTRO, schedule } from "../src/tour/timing.js";
import {
  chosen,
  films,
  manifestPath,
  published as out,
  readManifest,
  wordsOf,
} from "./published.js";

const ids = process.argv.slice(2);
const names = ids.length ? chosen(ids) : Object.keys(films);
mkdirSync(out, { recursive: true });
const manifest = readManifest();

function ffmpeg(args) {
  const { status, stderr } = spawnSync("ffmpeg", ["-v", "error", "-y", ...args], {
    encoding: "utf8",
  });
  if (status !== 0) throw new Error(`ffmpeg ${args.join(" ")}\n${stderr}`);
}

for (const name of names) {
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
  // The title card is fully in by then and still on screen.
  ffmpeg([
    "-ss",
    String(INTRO - 0.8),
    "-i",
    render,
    "-frames:v",
    "1",
    "-vf",
    "scale=1280:-1",
    "-quality",
    "80",
    `${out}${name}.webp`,
  ]);

  const { title, summary, transcript } = wordsOf(film);
  manifest[name] = {
    title,
    summary,
    duration: schedule(film).total,
    width: 1920,
    height: 1080,
    video: `${name}.mp4`,
    poster: `${name}.webp`,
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
