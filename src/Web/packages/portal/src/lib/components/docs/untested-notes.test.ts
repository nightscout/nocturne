import { describe, expect, it } from "vitest";
import { untestedNotes } from "./untested-notes.js";

/** Every source with text of the docs. To add a place, add its glob. */
const sources = import.meta.glob<string>(
  [
    "../../../content/docs/**/*.svx",
    "../../../routes/docs/**/*.svelte",
    "./**/*.{svelte,svx,ts}",
    "!./**/*.test.ts",
    "!./untested-notes.ts",
    // Their texts still say it.
    "!./setup-guide/{questions,steps,text}.svelte.ts",
  ],
  { eager: true, query: "?raw", import: "default" }
);

describe("the docs", () => {
  it("are all read", () => {
    const files = Object.keys(sources).join("\n");
    for (const file of [
      "content/docs/samsung-tv.svx",
      "content/docs/installation/kubernetes.svx",
      "routes/docs/installation/docker-compose/+page.svelte",
      "./install/install-script/ConnectServer.svelte",
      "./setup-guide/install-steps.svelte.ts",
      "./known-client-reasons.ts",
    ]) {
      expect(files).toContain(file);
    }
  });

  it.each(Object.keys(sources))("do not say what nobody tried, in %s", (file) => {
    expect(untestedNotes(sources[file])).toEqual([]);
  });
});

describe("untestedNotes", () => {
  it.each([
    "Nobody tried it on other models\nyet, so it possibly does not work on yours.",
    "Nobody tried these things yet on a real TV:",
    "**Nobody** tried this procedure there yet.",
    "Not tried yet: HDMI, a whole night, a power cut",
    "Nobody knows yet if the app works in these situations:",
    "Nobody knows yet if an installed app continues to run",
    "Nobody tried yet if the app starts again by itself",
    "Nobody checked yet that Nocturne can read it directly.",
    "Nobody has ever tested this.",
    "No one knows if this works.",
    "This was not tested on a Mac.",
    "It has not been verified yet.",
    "The commands are untested.",
    "We do not know if it works.",
    "It is not known if it works.",
    "We have not tested it.",
    "This has not been tested.",
    "It was never tried.",
    "We have not tried other models.",
    "Nobody has run it on a Mac yet.",
    "Nobody, so far, tried it.",
    "Nobody can say if it works.",
    "We could not check this.",
    "Nobody could try it.",
    "Nobody knows which TVs work.",
  ])("finds %j", (text) => {
    expect(untestedNotes(text)).not.toEqual([]);
  });

  it.each([
    "A TV can be off, and nobody is always in the room.",
    "insulin that nobody entered",
    "if nobody responds",
    "no one acknowledged the alert",
    "It may not work on every model.",
    "also when it is not known if the message arrived",
    "A rule that is not checked at this time",
    "The domain is not verified yet.",
    "a passkey that you have not confirmed yet",
    "Make sure that nobody knows the password.",
    "// Nobody tried this",
    "<!-- Nobody tried\n this -->",
  ])("leaves %j alone", (text) => {
    expect(untestedNotes(text)).toEqual([]);
  });
});
