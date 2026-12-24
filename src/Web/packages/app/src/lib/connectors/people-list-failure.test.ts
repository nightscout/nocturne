import { describe, expect, it } from "vitest";
import { ConnectorSyncReason } from "#lib/api/index.js";
import { peopleListFailure } from "./people-list-failure.svelte.js";

describe("peopleListFailure", () => {
  it("is null for a list, also an empty one", () => {
    expect(peopleListFailure({ supported: true, people: [] })).toBeNull();
  });

  it("asks for the sign-in details when the server needs them", () => {
    expect(peopleListFailure({ supported: true, signInNeeded: true })).toContain(
      "Enter the username and password"
    );
  });

  it.each([
    [ConnectorSyncReason.SignInCredentialsRefused, "did not accept the sign-in"],
    [ConnectorSyncReason.SignInWrongServer, "Server or Region"],
    [ConnectorSyncReason.SignInAccountLocked, "locked the account"],
    [ConnectorSyncReason.SignInAccountActionRequired, "needs your action"],
    [ConnectorSyncReason.UnreadableSettings, "saved settings"],
    [ConnectorSyncReason.SourceUnavailable, "Try again later"],
    [undefined, "Try again later"],
  ])("says what to do after %s, and promises no sync", (reason, words) => {
    const text = peopleListFailure({ supported: true, reason });
    expect(text).toContain(words);
    expect(text).not.toMatch(/sync/i);
  });

  it("says when the connector lists nobody", () => {
    expect(peopleListFailure({ supported: false })).toContain("cannot show the people");
  });
});
