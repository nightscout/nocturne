import { afterAll, beforeAll, expect, it } from "vitest";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import { errorMessage } from "./google-health-copy.svelte.js";

const disconnect = "Disconnect Google Health first.";

let restore: () => void;

// The module above loads before the translations do, as it can in the browser.
beforeAll(async () => {
  restore = await seedCatalogue([{ text: disconnect, de: "Zuerst trennen." }]);
}, 120_000);

afterAll(() => restore());

it("shows the sentence for a page error in the language of the page", async () => {
  const read = () => errorMessage("disconnect_first");

  expect(await renderInLanguage("en", { read })).toBe(disconnect);
  expect(await renderInLanguage("de", { read })).toBe("Zuerst trennen.");
});
