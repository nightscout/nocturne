import { describe, expect, it } from "vitest";
import { ConnectorSyncReason } from "#lib/api/index.js";
import { knownSyncReasonText, syncReasonText } from "./connector-sync-reason.svelte";

const generic = "The last sync failed. Try again, or check the connector settings.";

describe("connector sync reasons", () => {
  it.each(Object.values(ConnectorSyncReason))("has a sentence for %s", (reason) => {
    expect(knownSyncReasonText(reason)).toBeTruthy();
  });

  it.each([null, undefined, "", "NotAReason"])("shows the generic line for %j", (reason) => {
    expect(syncReasonText(reason)).toBe(generic);
  });

  it("does not echo text the server did not tag as a reason", () => {
    expect(syncReasonText("The Dexcom password was refused.")).toBe(generic);
  });
});
