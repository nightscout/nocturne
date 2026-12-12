import { describe, expect, it } from "vitest";
import { ConnectorSyncReason } from "#lib/api/index.js";
import { googleHealthErrorCodes } from "#lib/connectors/google-health-error-codes.js";
import { knownSyncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
import { errorMessage, knownErrorMessage } from "./google-health-copy.svelte";

describe("Google Health error copy", () => {
  it.each(googleHealthErrorCodes)("has a sentence for %s", (code) => {
    expect(knownErrorMessage(code)).toBeTruthy();
  });

  it("reads a code's sentence from the reason it travels as", () => {
    expect(errorMessage("rate_limited")).toBe(
      knownSyncReasonText(ConnectorSyncReason.GoogleHealthRateLimited)
    );
    expect(errorMessage("account_mismatch")).toBe(
      knownSyncReasonText(ConnectorSyncReason.GoogleHealthAccountMismatch)
    );
  });

  it("says one sentence once for a request code and the reason that shares its meaning", () => {
    expect(errorMessage("configure_first")).toBe(
      knownSyncReasonText(ConnectorSyncReason.GoogleHealthNotConnected)
    );
    expect(errorMessage("platform_not_configured")).toBe(
      knownSyncReasonText(ConnectorSyncReason.GoogleHealthNoClient)
    );
  });

  it("falls back to one generic sentence for a code it does not know", () => {
    expect(errorMessage("not_a_code")).toBe("The import could not be completed.");
  });
});
