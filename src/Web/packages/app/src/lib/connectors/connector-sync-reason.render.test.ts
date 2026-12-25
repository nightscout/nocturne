import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { ConnectorSyncReason } from "@nocturne/api-client";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import { syncReasonText } from "./connector-sync-reason.svelte.js";

const turnedOff = "The connector is turned off.";
const fetchFailed = "Nocturne could not fetch data from the service. Try again later.";

let restore: () => void;

// The module above loads before the translations do, as it can in the browser.
beforeAll(async () => {
  restore = await seedCatalogue([
    { text: turnedOff, de: "Der Connector ist aus." },
    { text: fetchFailed, de: "Keine Daten vom Dienst." },
  ]);
}, 120_000);

afterAll(() => restore());

describe("connector sync reasons under the production translation transform", () => {
  it.each([
    [ConnectorSyncReason.TurnedOff, turnedOff, "Der Connector ist aus."],
    [ConnectorSyncReason.FetchFailed, fetchFailed, "Keine Daten vom Dienst."],
  ])("shows the sentence for %s in the language of the page", async (reason, english, german) => {
    const read = () => syncReasonText(reason);

    expect(await renderInLanguage("en", { read })).toBe(english);
    expect(await renderInLanguage("de", { read })).toBe(german);
  });
});
