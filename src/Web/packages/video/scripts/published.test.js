import assert from "node:assert/strict";
import { test } from "node:test";
import {
  asPublished,
  chosen,
  films,
  readManifest,
  watchOf,
  withOldNotes,
  wordsOf,
} from "./published.js";

const film = (change = {}) => ({
  intro: { title: "Title", line: "Line" },
  scenes: [
    {
      heading: "Heading",
      beats: [
        { at: [0.5, 0.5], note: "One." },
        { at: [0.5, 0.5], note: "Two." },
      ],
    },
  ],
  ...change,
});
const entry = { ...wordsOf(film()), duration: 40, video: "a.mp4" };
const old = async (now) => (await withOldNotes({ a: entry }, { a: async () => now })).old;

test("a film whose script has the published words is not old", async () => {
  assert.deepEqual(await old(film()), []);
});

test("a moved cursor is not an old note", async () => {
  const moved = film();
  moved.scenes[0].beats[0].at = [0.1, 0.9];
  assert.deepEqual(await old(moved), []);
});

test("a changed note, heading, title or line makes a film old", async () => {
  const note = film();
  note.scenes[0].beats[1].note = "Three.";
  const fewer = film();
  fewer.scenes[0].beats.pop();
  const heading = film();
  heading.scenes[0].heading = "Other";
  for (const now of [
    note,
    fewer,
    heading,
    film({ intro: { title: "Other", line: "Line" } }),
    film({ intro: { title: "Title", line: "Other" } }),
  ])
    assert.deepEqual(await old(now), ["a"]);
});

test("a published film whose script is gone is not one to render", async () => {
  assert.deepEqual(await withOldNotes({ a: entry }, {}), { old: [], gone: ["a"] });
});

test("films are chosen by composition name, once each, and a wrong name is refused", () => {
  assert.deepEqual(chosen(["idp", "feature-bots", "idp"]), ["idp", "feature-bots"]);
  assert.throws(() => chosen(["idp", "bots"]), /Not a film: bots\./);
  assert.throws(() => chosen(["toString"]), /Not a film: toString\./);
});

const watched = (change) => {
  const made = film(change);
  made.watch = { title: "How", description: "What.", thumbnail: { scene: 0, beat: 1 } };
  made.scenes[0].chapter = "Look at one";
  return made;
};

test("a chapter starts when its scene is in view, and ends before the next one or the logo", () => {
  const two = watched();
  two.scenes.push({ ...two.scenes[0], chapter: "Look at two" });
  // Title 3.6s, camera 1.4s, two beats of 1.1s and 3.4s, and 0.3s before the next scene.
  assert.deepEqual(watchOf(two).chapters, [
    { name: "Look at one", start: 5, end: 16 },
    { name: "Look at two", start: 16, end: 25 },
  ]);
  assert.equal(watchOf(two).thumbnailAt, 12.2);
});

test("a published film keeps the times of the notes it was rendered with", () => {
  const long = watched();
  long.scenes[0].beats[1].note = "word ".repeat(40);
  const published = { ...wordsOf(film()), duration: 21.7 };
  assert.deepEqual(watchOf(asPublished(long, published)), watchOf(watched()));

  assert.equal(asPublished(long, { ...published, duration: 30 }), undefined);
  long.scenes[0].beats.pop();
  assert.equal(asPublished(long, published), undefined);
});

test("every film says what its page shows", async () => {
  const titles = new Set();
  for (const [id, load] of Object.entries(films)) {
    const script = await load();
    const { watch, thumbnailAt, chapters } = watchOf(script);
    assert.ok(watch.title && !titles.has(watch.title), `${id}: a title of its own`);
    titles.add(watch.title);
    const { length } = watch.description;
    assert.ok(length >= 150 && length <= 160, `${id}: a description of 150 to 160 characters`);
    assert.ok(thumbnailAt > chapters[0].start, `${id}: a thumbnail`);
    assert.equal(new Set(chapters.map(({ name }) => name || id)).size, script.scenes.length, id);
  }
});

test("the page of each published film says what its script says", async () => {
  let compared = 0;
  for (const [name, entry] of Object.entries(readManifest())) {
    const script = films[name] && asPublished(await films[name](), entry);
    // Its scenes changed after the render, which then no longer follows from the script.
    if (!script) continue;
    const { watch, thumbnailAt, chapters } = entry;
    assert.deepEqual(
      { watch, thumbnailAt, chapters },
      watchOf(script),
      `run \`node scripts/publish.js --watch ${name}\` and commit the result`
    );
    compared++;
  }
  assert.ok(compared > 0);
});

test("every film of both kinds loads with the words the manifest keeps", async () => {
  assert.ok(Object.hasOwn(films, "agp") && Object.hasOwn(films, "feature-trackers"));
  for (const [id, load] of Object.entries(films)) {
    const { title, summary, transcript } = wordsOf(await load());
    assert.ok(title && summary && transcript.length, id);
  }
});
