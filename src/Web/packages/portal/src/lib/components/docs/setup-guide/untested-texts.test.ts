import { globSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { matrix } from "./matrix.js";

/*
 * The guide says what a doubt means for the person, such as "Nocturne may not get its data". That
 * nobody checked something is work for the project, and it helps no reader.
 */

const TRIED =
  "(?:tr(?:y|ied)|test(?:ed)?|check(?:ed)?|know[sn]?|knew|confirm(?:ed)?|verif(?:y|ied))";
const UNTESTED = new RegExp(
  [
    `\\b(?:nobody|no one|no-one|we (?:did not|do not|don['’]t|have not|haven['’]t|could not|cannot))\\b[^.?!]{0,40}\\b${TRIED}\\b`,
    `\\b(?:not|(?:is|are|was|were|has|have)n['’]t) (?:yet )?(?:been |be )?(?:tried|tested|checked|confirmed|verified)\\b`,
    `\\b(?:never|nowhere) (?:tried|tested|checked)\\b`,
    `\\bun(?:tested|tried|confirmed|verified|checked)\\b`,
    `\\bit is (?:not known|unknown|unclear)\\b`,
    `\\bthe guide (?:does not|doesn['’]t) know\\b`,
  ].join("|"),
  "i"
);

const src = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const files = ["setup-guide", "install"].flatMap((folder) =>
  globSync(`${folder}/**/*.{ts,svelte,svx}`, { cwd: src }).filter(
    (file) => !file.includes(".test.")
  )
);
/** A comment is for the people who write the guide. */
const withoutComments = (text: string) =>
  text
    .replace(/<!--[\s\S]*?-->/g, "")
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/(^|\s)\/\/.*$/gm, "$1");

describe("no text says that nobody tried, checked or knows something", () => {
  it("in the guide and its installation guides", () => {
    expect(files.length).toBeGreaterThan(50);
    const found = files.flatMap((file) =>
      withoutComments(readFileSync(resolve(src, file), "utf8"))
        .replace(/\s*\n\s*(?=[a-z])/g, " ")
        .split("\n")
        .filter((line) => UNTESTED.test(line))
        .map((line) => `${file}: ${line.trim()}`)
    );
    expect(found).toEqual([]);
  });

  it("in the notes of the matrix that the guide shows", () => {
    const notes = [
      ...matrix.sensors.flatMap(({ id }) => matrix.sensorApps(id)),
      ...matrix.pumps.flatMap(({ id }) => matrix.systemsFor(id)),
    ].flatMap(({ note }) => note ?? []);
    expect(notes.length).toBeGreaterThan(0);
    expect(notes.filter((note) => UNTESTED.test(note))).toEqual([]);
  });

  it.each([
    "Nobody checked yet that Nocturne can read it directly.",
    "Nobody tried other TV models.",
    "Nobody knows yet if the app works.",
    "No one has tested this.",
    "Nobody has had the time to test it.",
    "This hasn't been tested on a Mac.",
    "The app wasn’t checked.",
    "This could not be confirmed.",
    "The guide does not know a sensor with that name.",
    "We could not confirm all that the app reads.",
    "We have not yet tried it on a phone.",
    "This is not tested on a Mac.",
    "It is not known if this works.",
    "The app is untested on Linux.",
  ])("and the rule finds: %s", (text) => {
    expect(text).toMatch(UNTESTED);
  });

  it.each([
    "Nocturne may not get glucose from it directly.",
    "If you do not know these names, select “Nothing else”.",
    "I do not know the password",
    "Nobody uses Nightscout now.",
    "Send a test alert.",
    "Nocturne does not know your Telegram account yet.",
  ])("and not: %s", (text) => {
    expect(text).not.toMatch(UNTESTED);
  });
});
