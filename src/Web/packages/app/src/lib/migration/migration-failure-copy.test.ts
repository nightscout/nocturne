import { describe, expect, it } from "vitest";
import {
  MigrationConnectionFailure,
  MigrationFailureCause,
  MigrationJobState,
  MigrationSkipCause,
} from "#lib/api/index.js";
import {
  collectionFailureText,
  collectionSkipText,
  connectionFailureText,
  migrationRunNote,
  migrationRunNoteIsFault,
} from "./migration-failure-copy.svelte";

const leak = "Could not connect to mongodb://owner:hunter2@db.example/ns";

describe("migration failure copy", () => {
  it.each(Object.values(MigrationConnectionFailure))(
    "has a sentence for connection failure %s",
    (reason) => {
      expect(connectionFailureText(reason).length).toBeGreaterThan(10);
      if (reason !== MigrationConnectionFailure.Failed) {
        expect(connectionFailureText(reason)).not.toBe(connectionFailureText("NotAReason"));
      }
    }
  );

  it.each(Object.values(MigrationFailureCause).filter((c) => c !== MigrationFailureCause.Unknown))(
    "has its own sentence for collection failure %s",
    (cause) => {
      expect(collectionFailureText(cause).length).toBeGreaterThan(10);
      expect(collectionFailureText(cause)).not.toBe(collectionFailureText(null));
    }
  );

  it.each(Object.values(MigrationSkipCause).filter((c) => c !== MigrationSkipCause.Unknown))(
    "has its own sentence for skip %s",
    (cause) => {
      expect(collectionSkipText(cause).length).toBeGreaterThan(10);
      expect(collectionSkipText(cause)).not.toBe(collectionSkipText(null));
    }
  );

  it("says whether the secret was missing or the request was refused", () => {
    expect(connectionFailureText(MigrationConnectionFailure.ApiSecretMissing)).toBe(
      "Enter the API secret."
    );
    expect(connectionFailureText(MigrationConnectionFailure.Refused)).toBe(
      "Nightscout refused the request. A firewall, a proxy or the API secret can cause this."
    );
    expect(collectionFailureText(MigrationFailureCause.ApiSecretRejected)).toBe(
      "Nightscout refused access to this data. Check the API secret and start the import again."
    );
  });

  it.each([null, undefined, "", "NotAReason", leak])(
    "falls back to the generic line for %j",
    (reason) => {
      expect(connectionFailureText(reason)).toBe(
        "The connection test failed. Check the details and try again."
      );
      expect(collectionFailureText(reason)).toBe(
        "This data was not imported. Start the import again."
      );
      expect(collectionSkipText(reason)).toBe("This data was skipped.");
    }
  );

  it("never echoes a string the server sent", () => {
    expect(connectionFailureText(leak)).not.toContain("hunter2");
    expect(collectionFailureText(leak)).not.toContain("hunter2");
    expect(collectionSkipText(leak)).not.toContain("hunter2");
  });

  it("gives a failed run one fixed fault line", () => {
    const run = { state: MigrationJobState.Failed, hasFailures: true };
    expect(migrationRunNote(run)).toContain("The import failed.");
    expect(migrationRunNoteIsFault(run)).toBe(true);
  });

  it("tells a skip from a fault on a completed run", () => {
    const skipped = { state: MigrationJobState.Completed, hasUnimportedCollections: true };
    const failed = { ...skipped, hasFailures: true };
    expect(migrationRunNote(skipped)).toBe("Some collections were skipped.");
    expect(migrationRunNoteIsFault(skipped)).toBe(false);
    expect(migrationRunNote(failed)).toContain("were not imported");
    expect(migrationRunNoteIsFault(failed)).toBe(true);
  });

  it.each([
    { state: MigrationJobState.Completed },
    { state: MigrationJobState.Completed, hasFailures: false, hasUnimportedCollections: false },
    { state: MigrationJobState.Cancelled },
    { state: MigrationJobState.Running },
    {},
  ])("has no note for %j", (run) => {
    expect(migrationRunNote(run)).toBeNull();
  });

  it("gives an interrupted run its own fault line", () => {
    const run = { state: MigrationJobState.Interrupted };
    expect(migrationRunNote(run)).toBe(
      "The import stopped because the server restarted. Start it again."
    );
    expect(migrationRunNoteIsFault(run)).toBe(true);
  });

  it.each([
    [{ state: MigrationJobState.Completed, hasFailures: true }, true],
    [{ state: MigrationJobState.Completed, hasFailures: false }, false],
    [{ state: MigrationJobState.Cancelled }, false],
    [{}, false],
  ])("says whether %j is a fault", (run, expected) => {
    expect(migrationRunNoteIsFault(run)).toBe(expected);
  });
});
