/**
 * Prints when each beat of a film is on screen, and the `--at` list to snapshot them all: `node
 * scripts/beats.js [--features] <name>`.
 */
import { sampleTimes, schedule } from "../src/tour/timing.js";
import { kindOf } from "./kind.js";

const kind = kindOf(process.argv.slice(2));
const [name] = kind.names;
if (!kind.list[name]) {
  console.error(`usage: node scripts/beats.js [--features] <${Object.keys(kind.list).join("|")}>`);
  process.exit(1);
}

const film = await kind.loadFilm(name);
const { outro, total } = schedule(film);
const times = sampleTimes(film);
film.scenes.forEach((scene, i) => {
  console.log(scene.heading);
  scene.beats.forEach((beat, j) =>
    console.log(`  ${times[i][j].toFixed(2).padStart(6)}s  ${beat.note}`)
  );
});
console.log(`logo from ${(outro + 1.4).toFixed(2)}s, ends ${total}s`);
console.log(`\n--at ${times.flat().join(",")}`);
