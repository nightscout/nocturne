import { beforeAll, describe, expect, it } from "vitest";
import { loadLocales } from "wuchale/load-utils/server";
import * as main from "@nocturne/translations/main.loader.server.svelte.js";
import { ConnectorSyncReason } from "@nocturne/api-client";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { syncReasonText } from "./connector-sync-reason.svelte.js";

describe("connector sync reasons under the production translation transform", () => {
  // The module above loads before the translations do, as it can in the browser.
  beforeAll(async () => {
    await loadLocales(main.key, main.loadCount, main.loadCatalog, ["en"]);
  });

  it.each(Object.values(ConnectorSyncReason))("shows a sentence for %s", async (reason) => {
    const text = await renderInLanguage("en", { read: () => syncReasonText(reason) ?? "" });

    expect(text).toMatch(/^[A-Z].*\.$/);
    expect(text).not.toContain("i18n-404");
  });
});
