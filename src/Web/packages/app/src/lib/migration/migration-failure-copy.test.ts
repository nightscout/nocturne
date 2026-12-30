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
  migrationProblemMessages,
  migrationRunNote,
  migrationRunNoteIsFault,
  completedImportResult,
  stoppedAtSource,
  stoppedImportText,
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

  it("gives a run that lost its starter that reason instead of the source details", () => {
    const run = {
      state: MigrationJobState.Failed,
      collectionProgress: { subjects: { failureCause: MigrationFailureCause.StarterRemoved } },
    };
    expect(migrationRunNote(run)).toBe(collectionFailureText(MigrationFailureCause.StarterRemoved));
    expect(migrationRunNoteIsFault(run)).toBe(true);
  });

  it.each([
    [MigrationFailureCause.ApiSecretRejected, true],
    [MigrationFailureCause.Unreachable, true],
    [MigrationFailureCause.Status, true],
    [MigrationFailureCause.StarterRemoved, false],
  ])("gives a run that failed before any collection its cause %s", (failureCause, atSource) => {
    const run = { state: MigrationJobState.Failed, failureCause, collectionProgress: {} };
    const sentence = collectionFailureText(failureCause);
    expect(stoppedImportText(run, { retryHere: true })).toBe(sentence);
    expect(stoppedAtSource(run)).toBe(atSource);
    expect(migrationRunNote(run)).toBe(sentence);
  });

  it("reads the cause of the run before the causes of its collections", () => {
    const collectionProgress = {
      subjects: { failureCause: MigrationFailureCause.ApiSecretRejected },
    };
    const run = { state: MigrationJobState.Failed, collectionProgress };
    const own = { ...run, failureCause: MigrationFailureCause.Unreachable };
    const unknown = { ...run, failureCause: MigrationFailureCause.Unknown };
    const text = (r: typeof run) => stoppedImportText(r, { retryHere: true });
    expect(text(own)).toBe(collectionFailureText(MigrationFailureCause.Unreachable));
    expect(text(unknown)).toBe(collectionFailureText(MigrationFailureCause.ApiSecretRejected));
    // The lanes beside the note give the cause already.
    expect(migrationRunNote(own)).toContain("The import failed.");
  });

  it.each([
    [false, { entries: { documentsMigrated: 0 } }, "complete"],
    [true, { entries: { documentsMigrated: 0 }, treatments: {} }, "nothing"],
    [true, { entries: { documentsMigrated: 1 }, treatments: {} }, "partial"],
    [true, undefined, "partial"],
  ])(
    "says how a completed run ended (faults: %s, %j)",
    (hasFailures, collectionProgress, ended) => {
      const run = { state: MigrationJobState.Completed, hasFailures, collectionProgress };
      expect(completedImportResult(run)).toBe(ended);
    }
  );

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

describe("migration problem copy", () => {
  it("words every code a refused start carries, with the sentence the connection test uses", () => {
    const messages = migrationProblemMessages();

    expect(messages).toEqual({
      private_address_not_approved:
        "The connector uses an address on the private network of the server. Open the connector settings, save them and allow the address. Then try again.",
      migration_url_invalid: connectionFailureText(MigrationConnectionFailure.NightscoutUrlInvalid),
      migration_url_missing: connectionFailureText(MigrationConnectionFailure.NightscoutUrlMissing),
      migration_mongo_connection_missing: connectionFailureText(
        MigrationConnectionFailure.MongoConnectionStringMissing
      ),
      migration_mongo_database_missing: connectionFailureText(
        MigrationConnectionFailure.MongoDatabaseNameMissing
      ),
      migration_mongo_database_invalid: connectionFailureText(
        MigrationConnectionFailure.MongoDatabaseNameInvalid
      ),
      migration_mongo_connection_invalid: connectionFailureText(
        MigrationConnectionFailure.MongoConnectionStringInvalid
      ),
      migration_mongo_sign_in_unsupported: connectionFailureText(
        MigrationConnectionFailure.MongoSignInUnsupported
      ),
      migration_connector_not_saved: "Your Nightscout connection is not saved yet.",
      migration_connector_no_url:
        "Your Nightscout connection has no URL. Enter it in the connection settings.",
      migration_already_running: "An import is already running. Wait for it to finish.",
    });
  });
});
