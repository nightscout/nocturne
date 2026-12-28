import { afterAll, beforeAll, describe, expect, it } from "vitest";
import {
  MigrationConnectionFailure,
  MigrationFailureCause,
  MigrationSkipCause,
} from "@nocturne/api-client";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import {
  collectionFailureText,
  collectionSkipText,
  connectionFailureText,
} from "./migration-failure-copy.svelte.js";

const connection = "Enter the Nightscout URL.";
const failure = "Nocturne could not save this data. Start the import again.";
const skip = "Skipped. This Nightscout has no profile to import.";

let restore: () => void;

// The module above loads before the translations do, as it can in the browser.
beforeAll(async () => {
  restore = await seedCatalogue([
    { text: connection, de: "Nightscout-URL eingeben." },
    { text: failure, de: "Nicht gespeichert." },
    { text: skip, de: "Kein Profil." },
  ]);
}, 120_000);

afterAll(() => restore());

describe("migration copy under the production translation transform", () => {
  it.each<[string, () => string, string, string]>([
    [
      "a connection test",
      () => connectionFailureText(MigrationConnectionFailure.NightscoutUrlMissing),
      connection,
      "Nightscout-URL eingeben.",
    ],
    [
      "a failed collection",
      () => collectionFailureText(MigrationFailureCause.Internal),
      failure,
      "Nicht gespeichert.",
    ],
    [
      "a skipped collection",
      () => collectionSkipText(MigrationSkipCause.NoProfileEndpoint),
      skip,
      "Kein Profil.",
    ],
  ])("shows the sentence for %s in the language of the page", async (_, read, english, german) => {
    expect(await renderInLanguage("en", { read })).toBe(english);
    expect(await renderInLanguage("de", { read })).toBe(german);
  });
});
