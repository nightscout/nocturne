import { describe, expect, it } from "vitest";
import { untestedNotes } from "../untested-notes.js";
import { matrix } from "./matrix.js";

/** Every source with text of the guide and of its installation guides. */
const sources = import.meta.glob<string>(
  [
    "./**/*.{ts,svelte}",
    "../install/**/*.{ts,svelte,svx}",
    "!./**/*.test.ts",
    "!../install/**/*.test.ts",
  ],
  { eager: true, query: "?raw", import: "default" }
);

/** The guide also says it of itself, and in other words than the other docs. */
const OF_THE_GUIDE = [
  /\bthe guide (?:does not|doesn['’]t) know\b/i,
  /\b(?:we are|we['’]re) not sure\b/i,
  /\b(?:nobody|no one) (?:has |have |ever |has ever )?used\b/i,
  /\b(?:it|this|that) (?:is not|isn['’]t) confirmed\b/i,
  /\b(?:it is|it['’]s) not clear (?:yet )?(?:if|whether|how|that|which|what)\b/i,
];
const found = (text: string) => [
  ...untestedNotes(text),
  // The comments are for the people who write the guide.
  ...OF_THE_GUIDE.flatMap(
    (rule) => rule.exec(text.replace(/<!--[\s\S]*?-->|\/\*[\s\S]*?\*\/|(?<!:)\/\/.*/g, "")) ?? []
  ),
];

describe("no text says that nobody tried, checked or knows something", () => {
  it("has all the texts", () => {
    const files = Object.keys(sources).join("\n");
    for (const file of [
      "questions.svelte.ts",
      "steps.svelte.ts",
      "text.svelte.ts",
      "PlanMap.svelte",
    ]) {
      expect(files).toContain(`./${file}`);
    }
    expect(files).toContain("../install/");
  });

  it.each(Object.keys(sources))("in %s", (file) => {
    expect(found(sources[file])).toEqual([]);
  });

  it("in the notes of the matrix that the guide shows", () => {
    const notes = [
      ...matrix.sensors.flatMap(({ id }) => matrix.sensorApps(id)),
      ...matrix.pumps.flatMap(({ id }) => matrix.systemsFor(id)),
    ].flatMap(({ note }) => note ?? []);
    expect(notes.length).toBeGreaterThan(0);
    expect(notes.flatMap(found)).toEqual([]);
  });

  it.each([
    "Nobody checked yet that Nocturne can read it directly.",
    "We can't confirm this.",
    "Nobody can say if it works.",
    "It is not clear if this works.",
    "We could not confirm all that the app reads.",
    "We are not sure that this works.",
    "Nobody has used it on a Mac.",
    "This is not confirmed.",
    "The guide does not know a sensor with that name.",
  ])("and the rule finds: %s", (text) => {
    expect(found(text)).not.toEqual([]);
  });

  it.each([
    "Nocturne may not get glucose from it directly.",
    "Make sure that nobody knows the password.",
    "I do not know the password",
    "Nobody uses Nightscout now.",
    "Nocturne does not know your Telegram account yet.",
  ])("and not: %s", (text) => {
    expect(found(text)).toEqual([]);
  });
});
